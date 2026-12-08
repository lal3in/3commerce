"use server";

import { cookies } from "next/headers";
import { revalidatePath } from "next/cache";
import { redirect } from "next/navigation";
import { CheckoutBlock, GATEWAY_URL, getCartSummary, readProblem, type CartSummaryDto } from "./gateway";
import { resolveStorefront } from "./storefront-context";
import { isCompleteDestination, QUOTE_ORIGIN, QUOTE_PARCEL, rememberShipDestination } from "./shipping-basis";

async function cartHeaders(): Promise<HeadersInit> {
  const store = await cookies();
  const cart = store.get("3c_cart");
  const session = store.get("3c_session");
  const headers: Record<string, string> = { "content-type": "application/json" };
  const cookieParts: string[] = [];
  if (cart) cookieParts.push(`3c_cart=${cart.value}`);
  if (session) cookieParts.push(`3c_session=${session.value}`);
  if (cookieParts.length) headers["cookie"] = cookieParts.join("; ");
  return headers;
}

async function relayCartCookie(response: Response): Promise<void> {
  const match = response.headers.get("set-cookie")?.match(/3c_cart=([^;]+)/);
  if (match) {
    const store = await cookies();
    store.set("3c_cart", match[1], { httpOnly: true, sameSite: "lax", path: "/" });
  }
}

export async function addToCart(productId: string, variantId?: string, quantity = 1, currency?: string): Promise<void> {
  // Name the active storefront (header + body hint, as checkout does): Ordering refuses a product that is not published
  // on it (ADR-0079), so the cart never takes a line checkout would refuse.
  const storefront = await resolveStorefront();
  const headers: Record<string, string> = { ...((await cartHeaders()) as Record<string, string>) };
  if (storefront) {
    headers["X-3C-Tenant-Id"] = storefront.tenantId;
    headers["X-3C-Storefront-Id"] = storefront.id;
  }
  const response = await fetch(`${GATEWAY_URL}/api/ordering/cart/items`, {
    method: "POST",
    headers,
    body: JSON.stringify({ productId, variantId, quantity: Math.max(1, quantity), currency, storefrontId: storefront?.id ?? null }),
  });
  await relayCartCookie(response);
  revalidatePath("/cart");
}

export async function updateCartQuantity(productId: string, variantId: string | null, quantity: number): Promise<void> {
  const suffix = variantId ? `${productId}/${variantId}` : productId;
  await fetch(`${GATEWAY_URL}/api/ordering/cart/items/${suffix}`, {
    method: "PUT",
    headers: await cartHeaders(),
    body: JSON.stringify({ quantity }),
  });
  revalidatePath("/cart");
  revalidatePath("/checkout");
}

export async function removeFromCart(productId: string, variantId?: string | null): Promise<void> {
  const suffix = variantId ? `${productId}/${variantId}` : productId;
  await fetch(`${GATEWAY_URL}/api/ordering/cart/items/${suffix}`, {
    method: "DELETE",
    headers: await cartHeaders(),
  });
  revalidatePath("/cart");
  revalidatePath("/checkout");
}

// `field`: the request field a refused checkout names (ADR-0063 P3 business block, e.g. "buyer.taxId").
// attempt (ADR-0074): checkout answers this form has had that SPENT their Idempotency-Key. The form sends
// `<key minted per page render>:<attempt>`, so a retry after a timeout re-attaches to the same order (same key), while a
// submission after any other answer — a refusal the shopper fixes, a declined card — is a new checkout (new key).
export type CheckoutState = { error?: string; field?: string; attempt?: number };
// quoteId (ADR-0071): the quote Fulfillment RECORDED for this rate. Checkout is sent the id, never the amount, and
// charges what Fulfillment recorded.
export type ShippingRate = { carrier: string; service: string; serviceName: string; amountMinor: number; currency: string; estimatedDays: number; expiresAt: string; quoteId: string };

/**
 * Quote the entered destination and offer the rates checkout can actually charge (ADR-0071): only those Fulfillment
 * recorded IN THE CART'S CURRENCY. A carrier that answers in another currency is not offered — nothing converts
 * currencies, and checkout would refuse it. With no rate left, checkout charges the currency's flat fallback
 * (`flatShippingMinor`, from the cart summary), and the preview is re-priced on that.
 */
export async function quoteCheckoutShipping(
  formData: FormData,
  cartCurrency: string,
  flatShippingMinor: number | null,
): Promise<{ rates?: ShippingRate[]; summary?: CartSummaryDto | null; error?: string }> {
  const destination = {
    name: String(formData.get("shippingName") || "Checkout"),
    line1: String(formData.get("shippingLine1") || ""),
    city: String(formData.get("shippingCity") || ""),
    postcode: String(formData.get("shippingPostcode") || ""),
    country: String(formData.get("shippingCountry") || ""),
  };
  if (!isCompleteDestination(destination)) {
    return { error: "Enter a complete shipping address before getting rates." };
  }

  const storefront = await resolveStorefront();
  const response = await fetch(`${GATEWAY_URL}/api/fulfillment/shipping/quote`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({
      // The tenant + storefront the quote is recorded for: checkout refuses a quote asked for another store.
      tenantId: storefront?.tenantId ?? null,
      storefrontId: storefront?.id ?? null,
      destination,
      // Shared with the cart preview's quote (ADR-0051): the same origin and parcel, so the rate the
      // preview scored free shipping against is the rate offered here.
      origin: QUOTE_ORIGIN,
      parcel: QUOTE_PARCEL,
      currency: cartCurrency,
    }),
    cache: "no-store",
  });
  if (!response.ok) return { error: "Could not retrieve shipping rates. Try again." };
  const body = (await response.json()) as { rates: (Omit<ShippingRate, "expiresAt" | "quoteId"> & { quoteId?: string | null })[]; expiresAt: string };
  const rates = inCurrency(body.rates, cartCurrency).map((rate) => ({ ...rate, expiresAt: body.expiresAt }));

  // Remember where this order is going. A guest has no saved address, so this is the only way the CART
  // preview learns the destination — and the shipping address is required for anything that ships, so it
  // exists as soon as the shopper asks for rates.
  await rememberShipDestination(destination);

  // Re-price on the rate that is about to be preselected: the promotion contest is decided on the
  // shipping amount (a free-shipping promotion is worth exactly that much), so the totals on this page
  // must be the ones checkout will charge for the chosen rate — not the ones from before the address
  // was known.
  const summary = await summaryForShippingRate(
    rates[0]?.amountMinor ?? flatShippingMinor,
    destination.country,
    String(formData.get("couponCode") || "") || null,
  );
  return { rates, summary };
}

/**
 * The cart summary re-priced against one selected carrier rate (ADR-0051). Called whenever the shopper
 * changes the shipping option, because a free-shipping promotion is worth exactly the rate it waives:
 * upgrading to express can legitimately change which promotion wins, and the page must show the winner
 * checkout will apply rather than the one that won at the previous rate.
 */
/** The recorded rates checkout can charge: a quote id, and the cart's own currency (ADR-0071). */
function inCurrency<T extends { currency: string; quoteId?: string | null }>(rates: T[], currency: string): (T & { quoteId: string })[] {
  return rates.filter((rate): rate is T & { quoteId: string } =>
    Boolean(rate.quoteId) && rate.currency.toUpperCase() === currency.toUpperCase());
}

export async function summaryForShippingRate(
  shippingMinor: number | null,
  shipToCountry: string | null,
  couponCode: string | null,
): Promise<CartSummaryDto | null> {
  const storefront = await resolveStorefront();
  return getCartSummary(storefront?.id, couponCode ?? undefined, { shippingMinor, shipToCountry });
}

export async function submitCheckout(prev: CheckoutState, formData: FormData): Promise<CheckoutState> {
  const headers = await cartHeaders();
  // The checkout's Idempotency-Key (ADR-0074): minted per page render + this form's attempt counter (CheckoutForm).
  // A double click or a retry after a timeout carries the same key, and Ordering answers with the SAME order instead of
  // charging again.
  const checkoutKey = String(formData.get("checkoutKey") ?? "");
  const attempt = prev.attempt ?? 0;
  const profileResponse = await fetch(`${GATEWAY_URL}/api/identity/me`, { headers, cache: "no-store" });
  const profile = profileResponse.ok ? ((await profileResponse.json()) as { email: string }) : null;
  const email = profile?.email ?? String(formData.get("email") ?? "");
  const savedPaymentMethodId = String(formData.get("savedPaymentMethodId") ?? "");
  const paymentOption = String(formData.get("paymentOption") || "CreditCard");
  const cardNumber = String(formData.get("paymentCardNumber") || "").replace(/\D/g, "");
  // Resolve the active storefront up front so it can ride both the (gateway-stripped) headers and the
  // request body — the body hint is what attributes path-based demo stores (rev_5 / phase 2).
  const storefront = await resolveStorefront();
  const body = {
    email,
    storefrontId: storefront?.id ?? null,
    savedPaymentMethodId: savedPaymentMethodId && savedPaymentMethodId !== "new" ? savedPaymentMethodId : null,
    savePaymentMethod: Boolean(profile) && formData.get("savePaymentMethod") === "on",
    paymentOption,
    paymentInstrumentSummary: paymentSummary(paymentOption, cardNumber),
    shippingAddress: {
      name: String(formData.get("shippingName") || formData.get("name") || ""),
      line1: String(formData.get("shippingLine1") || formData.get("line1") || ""),
      city: String(formData.get("shippingCity") || formData.get("city") || ""),
      region: String(formData.get("shippingRegion") || formData.get("region") || "") || null,
      postcode: String(formData.get("shippingPostcode") || formData.get("postcode") || ""),
      country: String(formData.get("shippingCountry") || formData.get("country") || ""),
    },
    // The selected rate is sent as the quote Fulfillment recorded (ADR-0071) — never an amount: checkout charges the
    // recorded figure. None selected → checkout charges the cart currency's flat fallback.
    selectedShippingQuoteId: String(formData.get("selectedShippingQuoteId") || "") || null,
    selectedShippingService: String(formData.get("selectedShippingService") || "") || null,
    // Collect at warehouse (zero shipping, no carrier). The checkout endpoint validates eligibility
    // (a warehouse-fulfilled line) and rejects an ineligible cart.
    collectAtWarehouse: formData.get("collectAtWarehouse") === "true",
    // The coupon Ordering already validated for this cart (ADR-0052). Checkout re-validates and RESERVES
    // the redemption before authorizing payment, so a code that ran out in the meantime is refused
    // rather than charged at a discount we cannot honour.
    couponCode: String(formData.get("couponCode") || "") || null,
    // The bill-to address (ADR-0063 P3): the billing fields are rendered only when the shopper picks a billing
    // address other than "Same as shipping"; absent, Ordering bills to the shipping address.
    billingAddress: formData.has("billingName")
      ? {
          name: String(formData.get("billingName") || ""),
          line1: String(formData.get("billingLine1") || ""),
          city: String(formData.get("billingCity") || ""),
          region: String(formData.get("billingRegion") || "") || null,
          postcode: String(formData.get("billingPostcode") || ""),
          country: String(formData.get("billingCountry") || ""),
        }
      : null,
    // The optional business-purchase block (ADR-0063 P3). The scheme crosses HTTP as a NUMBER and is sent only
    // with a tax ID (Ordering refuses one without the other). Never changes the amount charged.
    buyer: businessBuyer(formData),
  };
  // Attribute the order to the active storefront (rev_5): Ordering reads these headers (and the body
  // storefrontId above) into CheckoutAttempt.TenantId/StorefrontId; else it falls back to the default.
  const checkoutHeaders: Record<string, string> = { ...(headers as Record<string, string>) };
  if (storefront) {
    checkoutHeaders["X-3C-Tenant-Id"] = storefront.tenantId;
    checkoutHeaders["X-3C-Storefront-Id"] = storefront.id;
  }
  if (checkoutKey) checkoutHeaders["Idempotency-Key"] = checkoutKey;

  const response = await fetch(`${GATEWAY_URL}/api/ordering/checkout`, {
    method: "POST",
    headers: checkoutHeaders,
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    // Every checkout refusal is problem+json (Ordering); show its `detail` — the reason in the shopper's
    // terms (components.md §5: errors render ProblemDetails messages) — else the generic fallback.
    const problem = await readProblem(response);
    const detail = typeof problem?.detail === "string" ? problem.detail.trim() : "";
    // A refused business block also names the input at fault (`field`), so the form can mark it and explain
    // it in the shopper's language.
    const field = typeof problem?.field === "string" ? problem.field : undefined;
    // Only "Payments did not answer in time" keeps the key: the order is recorded and may be paid, and submitting again
    // with the same key re-attaches to it. Every other answer spends the key — the next submission is a new checkout.
    const retrySameKey = problem?.checkoutBlock === CheckoutBlock.PaymentUnavailable;
    return { error: detail || "Checkout failed. Please review your cart and details.", field, attempt: retrySameKey ? attempt : attempt + 1 };
  }
  const result = (await response.json()) as { orderId: string };
  // mem_2: "Save to my account for next time" — only once the order is placed, only for a signed-in shopper.
  // Best effort: the order is already placed, so a refused save never turns it into an error.
  if (profile) {
    await saveCheckoutAddresses(formData, body.shippingAddress, body.billingAddress, headers as Record<string, string>);
  }
  // Remember only guest email so the confirmation page can offer account creation (FR-7).
  const cookieStore = await cookies();
  if (profile) {
    cookieStore.delete("3c_guest_email");
    cookieStore.delete("3c_guest_details");
  } else {
    cookieStore.set("3c_guest_email", body.email, { httpOnly: true, sameSite: "lax", path: "/", maxAge: 3600 });
    // Stash what the guest just typed so the post-checkout account offer isn't an empty form (mem_1).
    const details = JSON.stringify({ name: body.shippingAddress.name, phone: String(formData.get("phone") ?? "") });
    cookieStore.set("3c_guest_details", details, { httpOnly: true, sameSite: "lax", path: "/", maxAge: 3600 });
  }
  redirect(`/checkout/confirmation?order=${result.orderId}`);
}

type CheckoutAddress = { name: string; line1: string; city: string; region: string | null; postcode: string; country: string };

// Identity's AddressPurpose crosses HTTP as a NUMBER: 1 Billing · 2 Shipping.
async function saveCheckoutAddresses(
  formData: FormData,
  shipping: CheckoutAddress,
  billing: CheckoutAddress | null,
  headers: Record<string, string>,
): Promise<void> {
  const saves: { address: CheckoutAddress; purpose: number }[] = [];
  if (formData.get("shippingSaveToAccount") === "on") saves.push({ address: shipping, purpose: 2 });
  if (billing && formData.get("billingSaveToAccount") === "on") saves.push({ address: billing, purpose: 1 });
  for (const { address, purpose } of saves) {
    try {
      const response = await fetch(`${GATEWAY_URL}/api/identity/me/addresses`, {
        method: "POST",
        headers: { ...headers, "content-type": "application/json" },
        body: JSON.stringify({ ...address, line2: null, purpose, isDefault: false, country: address.country.toUpperCase() }),
        cache: "no-store",
      });
      if (!response.ok) console.warn(`checkout: saving the address to the account failed (${response.status})`);
    } catch (error) {
      console.warn("checkout: saving the address to the account failed", error);
    }
  }
}

function businessBuyer(formData: FormData) {
  if (formData.get("businessPurchase") !== "on") return null;
  const text = (key: string) => String(formData.get(key) ?? "").trim();
  const taxId = text("buyerTaxId");
  const scheme = Number(text("buyerTaxIdScheme"));
  return {
    companyName: text("buyerCompanyName"),
    taxId: taxId || null,
    taxIdScheme: taxId && Number.isInteger(scheme) && scheme > 0 ? scheme : null,
    taxIdJurisdiction: (taxId && text("buyerTaxIdJurisdiction")) || null,
  };
}

function paymentSummary(paymentOption: string, cardNumber: string) {
  if (paymentOption === "CreditCard" && cardNumber.length >= 4) {
    return `Credit card ending ${cardNumber.slice(-4)}`;
  }
  return paymentOption;
}

export type ConvertState = { error?: string; ok?: boolean };

// FR-7: post-purchase guest -> account. Registers with the checkout email; once the
// email is verified, the guest order attaches to the new account's order history.
export async function convertGuest(_prev: ConvertState, formData: FormData): Promise<ConvertState> {
  const firstName = String(formData.get("firstName") ?? "").trim();
  const lastName = String(formData.get("lastName") ?? "").trim();
  const phone = String(formData.get("phone") ?? "").trim();
  const dateOfBirth = String(formData.get("dateOfBirth") ?? "").trim();
  if (!firstName || !lastName || !phone || !dateOfBirth) {
    return { error: "First name, last name, phone and date of birth are required." };
  }

  const opt = (k: string) => {
    const v = String(formData.get(k) ?? "").trim();
    return v.length > 0 ? v : null;
  };
  const response = await fetch(`${GATEWAY_URL}/api/identity/convert-guest`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({
      email: String(formData.get("email") ?? ""),
      password: String(formData.get("password") ?? ""),
      title: opt("title"),
      firstName,
      middleName: opt("middleName"),
      lastName,
      preferredName: opt("preferredName"),
      phone,
      dateOfBirth,
      marketingConsent: formData.get("marketingConsent") === "on",
    }),
  });
  if (!response.ok) {
    return { error: "Could not create the account. Try a longer password." };
  }
  const cookieStore = await cookies();
  cookieStore.delete("3c_guest_email");
  cookieStore.delete("3c_guest_details");
  return { ok: true };
}
