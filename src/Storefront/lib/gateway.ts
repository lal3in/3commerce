import { cookies, headers as requestHeaders } from "next/headers";
import { resolveClientIp, signedClientIpHeaders } from "@/lib/client-ip";
import { storefrontAccessHeaders } from "@/lib/storefront-access";
import type { ThemeTokens } from "@/lib/theme";
import type { BusinessIdentityDto } from "@/lib/business-identity";

// The browser and server components talk ONLY to the YARP gateway (ADR-0011).
const GATEWAY_URL = process.env.GATEWAY_URL ?? "http://localhost:8080";

export type ProductHit = {
  id: string;
  slug: string;
  title: string;
  brand: string;
  minPriceMinor: number;
  currency: string;
  imageUrl: string | null;
  productType: number;
  /** Last change of the product (ISO 8601); absent on an older Catalog. Feeds the sitemap lastmod. */
  updatedAt?: string | null;
};

export type Variant = {
  id: string;
  sku: string;
  priceMinor: number;
  currency: string;
  inStock: boolean;
};

export type ProductDetail = {
  id: string;
  slug: string;
  title: string;
  brand: string;
  description: string;
  categorySlug: string | null;
  categoryName: string | null;
  attributes: Record<string, string>;
  imageUrls: string[];
  variants: Variant[];
  productType: number;
};

export type Category = { id: string; slug: string; name: string };

export type SearchResult = { hits: ProductHit[]; total: number };

/**
 * The shopper's address for the gateway's rate limiter, signed so a browser can't forge it (ADR-0081, lib/client-ip.ts).
 * EVERY server-side gateway call spreads this into its headers — without it the call counts against the storefront
 * server's own address, the one window all shoppers share. Empty outside a request or without CLIENT_IP_SIGNING_KEY.
 */
export async function clientIpHeaders(): Promise<Record<string, string>> {
  let forwardedFor: string | null = null;
  try {
    forwardedFor = (await requestHeaders()).get("x-forwarded-for");
  } catch {
    return {}; // no request scope (build time)
  }
  const ip = resolveClientIp(forwardedFor, Number(process.env.TRUSTED_PROXY_HOPS ?? "0"));
  return signedClientIpHeaders(ip, process.env.CLIENT_IP_SIGNING_KEY, Date.now() / 1000);
}

/**
 * Server-side fetch through the gateway, forwarding the session cookie (components.md §2), the shopper's IP and the
 * shopper's storefront access tokens (ADR-0083 — what opens a password-protected or previewed store).
 */
async function gatewayFetch(path: string, init?: RequestInit): Promise<Response> {
  const cookieStore = await cookies();
  const headers = new Headers(init?.headers);
  for (const [name, value] of Object.entries(await clientIpHeaders())) headers.set(name, value);
  for (const [name, value] of Object.entries(await storefrontAccessHeaders())) headers.set(name, value);
  const parts: string[] = [];
  const session = cookieStore.get("3c_session");
  const cart = cookieStore.get("3c_cart");
  if (session) parts.push(`3c_session=${session.value}`);
  if (cart) parts.push(`3c_cart=${cart.value}`);
  if (parts.length) headers.set("cookie", parts.join("; "));
  return fetch(`${GATEWAY_URL}${path}`, { ...init, headers });
}

export async function searchProducts(params: {
  q?: string;
  category?: string;
  attrs?: string;
  page?: number;
  pageSize?: number;
  // When set, prices come back in this currency and products with no tenant-set price in it are hidden.
  currency?: string;
  // Numeric ProductType filter (browse-by-type).
  type?: number;
  // When set, results are scoped to products PUBLISHED to this storefront (per-storefront merchandising).
  storefrontId?: string;
}): Promise<SearchResult> {
  const query = new URLSearchParams();
  if (params.q) query.set("q", params.q);
  if (params.category) query.set("category", params.category);
  if (params.attrs) query.set("attrs", params.attrs);
  if (params.currency) query.set("currency", params.currency);
  if (params.type) query.set("type", String(params.type));
  if (params.storefrontId) query.set("storefrontId", params.storefrontId);
  query.set("page", String(params.page ?? 1));
  query.set("pageSize", String(params.pageSize ?? 24));

  const response = await gatewayFetch(`/api/catalog/products?${query.toString()}`, {
    cache: "no-store",
  });
  if (!response.ok) {
    return { hits: [], total: 0 };
  }
  const hits = (await response.json()) as ProductHit[];
  const total = Number(response.headers.get("X-Total-Count") ?? hits.length);
  return { hits, total };
}

export async function getProduct(slug: string, currency?: string, storefrontId?: string): Promise<ProductDetail | null> {
  // Product pages are cacheable/ISR-friendly; revalidate periodically. Currency-specific when set, and
  // storefront-scoped when set (an unpublished product 404s just like it's hidden from the listing).
  const query = new URLSearchParams();
  if (currency) query.set("currency", currency);
  if (storefrontId) query.set("storefrontId", storefrontId);
  const qs = query.toString();
  const response = await gatewayFetch(`/api/catalog/products/${encodeURIComponent(slug)}${qs ? `?${qs}` : ""}`, {
    next: { revalidate: 300 },
  });
  return response.ok ? ((await response.json()) as ProductDetail) : null;
}

export async function listCategories(): Promise<Category[]> {
  const response = await gatewayFetch(`/api/catalog/categories`, { next: { revalidate: 600 } });
  return response.ok ? ((await response.json()) as Category[]) : [];
}

export type StorefrontTaxRegime = "None" | "AuGst" | "EuVat" | "UsSalesTax" | "Other";

export type StorefrontConfig = {
  // Non-secret identifiers forwarded at checkout for order attribution (X-3C-* headers).
  id: string;
  tenantId: string;
  name: string;
  publicUrl: string;
  currency: string;
  taxRegime: StorefrontTaxRegime;
  taxRateBasisPoints: number;
  // Storefront-wide discount in basis points (1000 = 10%; 0 = none). Deducted from the items' subtotal
  // only at checkout — shown as its own line in the cart/checkout summary so shown == charged.
  discountBps: number;
  // BCP-47 UI language this storefront defaults to (i18n_0). A shopper's `3c_locale` cookie overrides
  // it for their session. Independent of currency/tax — see i18n/request.ts.
  defaultLanguage: string;
  // Per-storefront theme token overrides (mt5_6), already sanitized server-side. Undefined → default look.
  // mergeTheme() re-sanitizes as defence-in-depth before these become CSS vars.
  theme?: Partial<ThemeTokens>;
  // Ship-to allowlist (ISO 3166-1 alpha-2). Empty = ships worldwide; non-empty = checkout limits the
  // country picker to these and the checkout API rejects anything outside the list.
  shipToCountries: string[];
  // ADR-0083: only an Active, Public store may be indexed. A store reached with an access token (its password, or an
  // operator's preview link) renders noindex and stays out of the sitemap and robots.txt.
  indexable: boolean;
};

/**
 * Who may see the storefront a host/slug names (ADR-0083): `open` with its config; `password` — a password-protected
 * store this shopper has not unlocked (only its id + name, for the password page); `hidden` — unknown, private,
 * invite-only, a preview without its link, or not live: all answered alike, so a hidden store's existence never shows.
 */
export type StorefrontGate =
  | { status: "open"; config: StorefrontConfig }
  | { status: "password"; storefrontId: string; name: string }
  | { status: "hidden" };

// Enum ordinals from Catalog StorefrontTaxRegime (System.Text.Json serializes enums as numbers).
const STOREFRONT_TAX_REGIME: Record<number, StorefrontTaxRegime> = {
  0: "None",
  1: "AuGst",
  2: "EuVat",
  3: "UsSalesTax",
  99: "Other",
};

// Resolve the active storefront's shopper-facing config (currency + tax) by canonical host
// (production) or PublicUrl path slug (local /{slug} demo). Returns null when no store THIS shopper may see matches
// (see getStorefrontGate for the password-protected case).
export async function getStorefrontConfig(params: { slug?: string; host?: string; currency?: string }): Promise<StorefrontConfig | null> {
  const gate = await getStorefrontGate(params);
  return gate.status === "open" ? gate.config : null;
}

// The storefront a host/slug/currency names, and whether this shopper may see it (ADR-0083).
export async function getStorefrontGate(params: { slug?: string; host?: string; currency?: string }): Promise<StorefrontGate> {
  const query = new URLSearchParams();
  if (params.host) query.set("host", params.host);
  if (params.slug) query.set("slug", params.slug);
  if (params.currency) query.set("currency", params.currency);
  if ([...query.keys()].length === 0) return { status: "hidden" };

  const response = await gatewayFetch(`/api/catalog/storefronts/public?${query.toString()}`, { cache: "no-store" });
  if (response.status === 403) {
    const problem = await readProblem(response);
    const storefrontId = typeof problem?.storefrontId === "string" ? problem.storefrontId : "";
    const name = typeof problem?.name === "string" ? problem.name : "";
    return storefrontId ? { status: "password", storefrontId, name } : { status: "hidden" };
  }
  if (!response.ok) return { status: "hidden" };
  const raw = (await response.json()) as Omit<StorefrontConfig, "taxRegime" | "defaultLanguage" | "theme" | "shipToCountries" | "discountBps" | "indexable"> & {
    taxRegime: StorefrontTaxRegime | number;
    defaultLanguage?: string;
    theme?: Partial<ThemeTokens> | null;
    shipToCountries?: string[];
    // Catalog serializes the field as `discountBasisPoints` (like `taxRateBasisPoints`); we expose it
    // as the shorter `discountBps` on StorefrontConfig.
    discountBasisPoints?: number;
    indexable?: boolean;
  };
  return {
    status: "open",
    config: {
      ...raw,
      taxRegime: typeof raw.taxRegime === "number" ? (STOREFRONT_TAX_REGIME[raw.taxRegime] ?? "Other") : raw.taxRegime,
      // Pre-i18n_0 storefronts (or an older Catalog) simply have no language configured → English.
      defaultLanguage: raw.defaultLanguage ?? "en",
      // Pre-mt5_6 storefronts (or an unthemed store) have no theme → the default look.
      theme: raw.theme ?? undefined,
      // Older Catalog with no allowlist field → empty (ships worldwide).
      shipToCountries: raw.shipToCountries ?? [],
      // Older Catalog with no discount field → 0 (no discount).
      discountBps: raw.discountBasisPoints ?? 0,
      // Older Catalog with no flag → not indexable (fail closed: noindex is harmless, indexing a private store is not).
      indexable: raw.indexable === true,
    },
  };
}

export type ProfileDto = {
  email: string;
  title: string | null;
  firstName: string | null;
  middleName: string | null;
  lastName: string | null;
  preferredName: string | null;
  phone: string | null;
  dateOfBirth: string | null;
  marketingConsent: boolean;
  emailVerified: boolean;
  // ADR-0063 P3b: the saved default business identity that prefills checkout's Business purchase block. Absent from
  // an older Identity → treated as none.
  businessIdentity?: BusinessIdentityDto | null;
};

export type { BusinessIdentityDto };

export type AddressPurpose = "Billing" | "Shipping" | "Both";

export type AddressDto = {
  id: string;
  purpose: AddressPurpose;
  isDefault: boolean;
  name: string;
  line1: string;
  line2: string | null;
  city: string;
  region: string | null;
  postcode: string;
  country: string;
};

export async function getProfile(): Promise<ProfileDto | null> {
  const response = await gatewayFetch(`/api/identity/me`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as ProfileDto) : null;
}

export async function getAddresses(): Promise<AddressDto[]> {
  const response = await gatewayFetch(`/api/identity/me/addresses`, { cache: "no-store" });
  if (!response.ok) return [];
  const addresses = (await response.json()) as Array<Omit<AddressDto, "purpose"> & { purpose: AddressPurpose | number }>;
  return addresses.map((address) => ({ ...address, purpose: normalizeAddressPurpose(address.purpose) }));
}

function normalizeAddressPurpose(purpose: AddressPurpose | number): AddressPurpose {
  if (purpose === 1 || purpose === "Billing") return "Billing";
  if (purpose === 2 || purpose === "Shipping") return "Shipping";
  return "Both";
}

export { GATEWAY_URL };

export type SavedPaymentMethodDto = {
  id: string;
  brand: string;
  last4: string;
  expMonth: number;
  expYear: number;
  isDefault: boolean;
  // mem_2: this card's own billing address (checkout's bill-to prefill). Absent from an older Payments → none.
  billingAddress?: CardBillingAddressDto | null;
};

/** A saved card's billing address (Payments, mem_2) — the bill-to shape. */
export type CardBillingAddressDto = {
  name: string;
  line1: string;
  city: string;
  region: string | null;
  postcode: string;
  country: string;
};

export async function getSavedPaymentMethods(): Promise<SavedPaymentMethodDto[]> {
  const response = await gatewayFetch(`/api/payments/payment-methods/`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as SavedPaymentMethodDto[]) : [];
}

// The signed-in customer's subscription (Payments /me/subscriptions). amountDueMinor (past due only) is what the
// unpaid period charges — the pinned price + any added tax, the same for every attempt (ADR-0057 amendment
// 2026-10-27). failureReason: RequiresAction | Failed | Cancelled | Error. nextRetryAt: the next scheduled retry
// (days 1, 3, 7 after the first failure); cancelsAfter: when an unpaid period cancels the subscription.
export type MySubscriptionDto = {
  id: string;
  orderId: string;
  productId: string;
  variantId: string | null;
  billingPeriod: string;
  priceMinor: number;
  quantity: number;
  currency: string;
  status: string;
  currentPeriodStart: string;
  currentPeriodEnd: string;
  amountDueMinor: number | null;
  failureReason: string | null;
  nextRetryAt: string | null;
  cancelsAfter: string | null;
};

// The list shape (Payments SubscriptionDto) — only what the account page shows.
export type SubscriptionSummaryDto = {
  id: string;
  orderId: string;
  productId: string;
  billingPeriod: string;
  priceMinor: number;
  currency: string;
  status: string;
  currentPeriodEnd: string;
  quantity?: number;
  nextRetryAt?: string | null;
};

export async function getMySubscriptions(): Promise<SubscriptionSummaryDto[]> {
  const response = await gatewayFetch(`/api/payments/me/subscriptions`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as SubscriptionSummaryDto[]) : [];
}

export async function getMySubscription(id: string): Promise<MySubscriptionDto | null> {
  const response = await gatewayFetch(`/api/payments/me/subscriptions/${encodeURIComponent(id)}`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as MySubscriptionDto) : null;
}

// A usage charge the signed-in customer owes (usage_charge_pay_page) — Payments MyUsageChargeDto. `kind` (1 Overage,
// 2 AutoLoad) and `meter` cross as NUMBERS; `amountDueMinor` is the pinned charge (price + any added tax) while owed.
export type MyUsageChargeDto = {
  reference: string;
  kind: number;
  meter: number;
  quantity: number;
  priceMinor: number;
  currency: string;
  status: string;
  amountDueMinor: number | null;
  failureReason: string | null;
  nextRetryAt: string | null;
  abandonsAfter: string | null;
  createdAt: string;
};

export async function getMyUsageCharges(): Promise<MyUsageChargeDto[]> {
  const response = await gatewayFetch(`/api/payments/me/usage-charges`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as MyUsageChargeDto[]) : [];
}

export async function getMyUsageCharge(reference: string): Promise<MyUsageChargeDto | null> {
  const response = await gatewayFetch(`/api/payments/me/usage-charges/${encodeURIComponent(reference)}`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as MyUsageChargeDto) : null;
}

export type CartItemDto = {
  productId: string;
  variantId: string | null;
  variantSku: string | null;
  slug: string;
  title: string;
  imageUrl: string | null;
  unitPriceMinor: number;
  currency: string;
  quantity: number;
};
export type CartDto = { cartId: string; items: CartItemDto[]; subtotalMinor: number; currency: string };

export async function getCart(): Promise<CartDto> {
  // Read-only: never sets cookies (forbidden in a Server Component render). The cart cookie
  // is established by the add-to-cart Server Action; an unkeyed read just returns empty.
  const response = await gatewayFetch(`/api/ordering/cart/`, { cache: "no-store" });
  if (!response.ok) {
    return { cartId: "", items: [], subtotalMinor: 0, currency: process.env.STORE_CURRENCY ?? "EUR" };
  }
  return (await response.json()) as CartDto;
}

export type AppliedPromotionDto = { promotionId: string; name: string; discountMinor: number };

// Re-exported so server components can keep importing everything from one place; the values themselves
// live in a client-safe module (this one pulls in next/headers).
export { PromotionBasis } from "./promotion-basis";

// The cart's money preview (ADR-0051). Ordering resolves the offer prices, the storefront-wide discount
// and every threshold promotion with the SAME evaluator checkout uses, so what the cart shows is what the
// shopper is charged. The storefront must never compute a promotion itself — GET /cart alone returns the
// ADD-TIME catalog price and knows nothing about promotions.
export type CartSummaryDto = {
  subtotalMinor: number;
  storefrontDiscountMinor: number;
  promotionDiscountMinor: number;
  itemsTotalMinor: number;
  freeShippingApplied: boolean;
  appliedPromotions: AppliedPromotionDto[];
  currency: string;
  // Coupon feedback (ADR-0052). Ordering runs the SAME validation checkout runs, so the shopper is told
  // before paying whether their code applies and, when it does not, exactly which rule refused it.
  couponStatus: CouponStatus;
  couponCode: string | null;
  couponPromotionName: string;
  // How settled the promotion decision is (ADR-0051). Settled/Quoted = these figures are what checkout
  // charges; Provisional = a shippable cart with no address yet where a free-shipping promotion is in
  // genuine contention, so the figures are the guaranteed FLOOR and free shipping only *may* apply.
  basis: import("./promotion-basis").PromotionBasis;
  // What the cart's RECURRING lines cost per period from the NEXT one on (ADR-0057). Absent/empty for a
  // cart with no subscription. These figures deliberately exclude any discount that does not ride
  // renewals — an introductory promotion, and the storefront-wide percentage — so this is the price the
  // shopper will actually be charged next period, not today's.
  renewals?: CartRenewalDto[] | null;
  // Why checkout would refuse this cart on this storefront (ADR-0059); absent/None when it would not.
  // Crosses HTTP as a NUMBER (platform invariant). On CurrencyMismatch the figures above are the UNPRICED
  // add-time subtotal in the cart's own currency — no promotion or discount was evaluated.
  checkoutBlock?: CheckoutBlock;
  checkoutBlockedReason?: string | null;
  storefrontCurrency?: string | null;
  // What checkout charges for shipping when no carrier rate is selected (ADR-0071): the cart currency's flat
  // fallback in ITS minor units, or null when that currency has none (checkout then needs a quoted rate).
  flatShippingMinor?: number | null;
  // The lines checkout would refuse (ADR-0079): a product no longer for sale here — Inactive, deleted, not published on
  // this store, its option gone — or with no price in the cart's currency. Absent/null when every line can be sold.
  unavailableLines?: CartUnavailableLineDto[] | null;
};

// Mirrors Ordering's ProductUnavailableReason (ADR-0079). Wire values — never renumbered.
export const ProductUnavailableReason = {
  None: 0,
  Inactive: 1,
  Deleted: 2,
  NotPublished: 3,
  UnknownVariant: 4,
  NotPricedInCurrency: 5,
} as const;
export type ProductUnavailableReason = (typeof ProductUnavailableReason)[keyof typeof ProductUnavailableReason];

export type CartUnavailableLineDto = {
  productId: string;
  variantId?: string | null;
  title: string;
  reason: ProductUnavailableReason;
};

// Mirrors Ordering's CheckoutBlock (ADR-0059). Wire values — never renumbered. GET /cart/summary only ever
// reports 0–2 in its body (a store it refuses — 4 / 11 / 21 — is a problem+json, read as "no summary");
// every POST /checkout refusal is problem+json carrying one of these as `checkoutBlock`.
export const CheckoutBlock = {
  None: 0,
  CurrencyMismatch: 1,
  SupplyUnavailable: 2,
  CartEmpty: 3,
  StorefrontRequired: 4,
  MixedCurrencyCart: 5,
  ShipToNotServed: 6,
  CollectNotEligible: 7,
  InvalidShippingSelection: 8,
  ShippingQuoteExpired: 9,
  CouponRefused: 10,
  StorefrontNotOpen: 11,
  SubscriptionRequiresMember: 12,
  SubscriptionRequiresVerifiedEmail: 13,
  SubscriptionRequiresSavedPaymentMethod: 14,
  PricesChanged: 15, // 409
  PaymentUnavailable: 16, // 503 — the order is recorded and may be paid (ADR-0074): retry with the SAME Idempotency-Key
  InvalidBuyerIdentity: 17, // ADR-0063 P3: the business-purchase block; `field` names the input
  ShippingQuoteCurrencyMismatch: 18, // ADR-0071: the selected rate is in another currency — refused, never converted
  ShippingUnavailable: 19, // 503 — Fulfillment did not resolve the quote; retry
  ShippingRateRequired: 20, // ADR-0071: no rate selected and the currency has no flat fallback
  UnknownStorefront: 21, // ADR-0072: not a storefront of this tenant (unknown, foreign, or no currency)
  InvalidIdempotencyKey: 22, // ADR-0074: the Idempotency-Key header is unusable
  CheckoutInProgress: 23, // 409 — ADR-0074: another request just checked this cart out
  CheckoutClosed: 24, // 409 — ADR-0074: this key's checkout was cancelled/expired; use a new key
  PaymentNotAuthorized: 25, // 402 — ADR-0074: Payments refused; the cart is restored, check out again with a new key
  OutOfStock: 26, // 409 — ADR-0078: warehouse stock can't cover the cart (nothing charged); `shortages` lists the lines
  StockUnavailable: 27, // 503 — ADR-0078: Fulfillment did not answer the stock reservation; nothing charged, retry
  ProductUnavailable: 28, // ADR-0079: a product is Inactive / deleted / unpublished here; `unavailableLines` lists them
  NotPricedInCurrency: 29, // ADR-0079 (audit F9): a line has no price in the cart's currency; `unpricedLines` lists them
  ShippingQuoteCartChanged: 30, // ADR-0080: the rate was quoted for other cart contents — get shipping rates again
  StorefrontAccessRequired: 31, // ADR-0083: a password-protected store without its access token (403)
} as const;
export type CheckoutBlock = (typeof CheckoutBlock)[keyof typeof CheckoutBlock];

// Mirrors Ordering's CartRefusal: the `cartRefusal` code on a refused POST/PUT /cart/items. Never renumbered.
export const CartRefusal = {
  None: 0,
  UnknownProduct: 1,
  UnknownVariant: 2,
  NotPricedInCurrency: 3,
  CurrencyConflict: 4, // 409
  LineNotFound: 5,
  ProductInactive: 6, // ADR-0079: not for sale
  ProductNotPublished: 7, // ADR-0079: not sold on this storefront
  ProductDeleted: 8, // ADR-0079: no longer exists
  StorefrontUnavailable: 9, // ADR-0083: a store this shopper may not see (private, preview or locked)
} as const;
export type CartRefusal = (typeof CartRefusal)[keyof typeof CartRefusal];

// RFC 9457 problem+json — the shape of every service error (AGENTS.md "Error Handling"). `detail` is the
// human sentence for this occurrence; the numeric codes are what a caller branches on, never the text.
export type ProblemDetails = {
  type?: string;
  title?: string;
  status?: number;
  detail?: string;
  traceId?: string;
  checkoutBlock?: CheckoutBlock;
  cartRefusal?: CartRefusal;
  couponStatus?: CouponStatus;
  [extension: string]: unknown;
};

/** The problem+json body of a failed response, or null when it carries none (or is not JSON). */
export async function readProblem(response: Response): Promise<ProblemDetails | null> {
  if (!(response.headers.get("content-type") ?? "").includes("json")) return null;
  try {
    const body: unknown = await response.json();
    return body !== null && typeof body === "object" && !Array.isArray(body) ? (body as ProblemDetails) : null;
  } catch {
    return null;
  }
}

// BillingPeriod crosses HTTP as a NUMBER (platform invariant), mirroring Contracts/Supply.BillingPeriod.
export type CartRenewalDto = {
  billingPeriod: number;
  amountMinor: number;
  // Exclusive store (US sales tax) with a non-zero rate: each renewal is charged amountMinor PLUS the storefront's
  // rate in force at the renewal, as checkout adds it to the first period (owner decision 2026-10-15) — render
  // "+ tax". Absent from an older Ordering → treated as false.
  taxAdded?: boolean;
};

// Mirrors Ordering's CouponStatus. Enums cross HTTP as NUMBERS (platform invariant), so these values are
// the wire contract and are never renumbered; each maps to its own localized `checkout.coupon.*` message.
export const CouponStatus = {
  None: 0,
  Applied: 1,
  UnknownCode: 2,
  Inactive: 3,
  NotStarted: 4,
  Expired: 5,
  WrongStorefront: 6,
  ThresholdNotMet: 7,
  UsageLimitReached: 8,
  CustomerLimitReached: 9,
} as const;
export type CouponStatus = (typeof CouponStatus)[keyof typeof CouponStatus];


export async function getCartSummary(
  storefrontId?: string,
  couponCode?: string,
  // The shipping basis for the promotion contest (ADR-0051): the carrier rate quoted for the shopper's
  // destination, and that destination's country. Omitted when no address is known yet — Ordering then
  // returns a provisional verdict rather than scoring free shipping against a guess.
  shipping?: { shippingMinor: number | null; shipToCountry: string | null },
): Promise<CartSummaryDto | null> {
  // Cookie-keyed like getCart, and never cached. Null on any non-OK response so callers fall back to
  // the plain cart's local math (no promotion rows) instead of failing the page.
  const params = new URLSearchParams();
  if (storefrontId) params.set("storefrontId", storefrontId);
  if (couponCode) params.set("couponCode", couponCode);
  if (shipping?.shippingMinor != null) params.set("shippingMinor", String(shipping.shippingMinor));
  if (shipping?.shipToCountry) params.set("shipToCountry", shipping.shipToCountry);
  const query = params.size > 0 ? `?${params.toString()}` : "";
  const response = await gatewayFetch(`/api/ordering/cart/summary${query}`, { cache: "no-store" });
  if (!response.ok) return null;
  return (await response.json()) as CartSummaryDto;
}

// A recorded rate (ADR-0071): checkout is sent `quoteId`, never the amount.
export type CartShippingRateDto = {
  carrier: string;
  service: string;
  serviceName: string;
  amountMinor: number;
  currency: string;
  estimatedDays: number;
  quoteId: string;
};
// The parcel one origin was packed into — what the rates priced (grams / millimetres).
export type CartShipmentDto = { originCountry: string; originPostcode: string; weightGrams: number; lengthMm: number; widthMm: number; heightMm: number };
export type CartShippingQuoteDto = {
  rates: CartShippingRateDto[];
  expiresAt: string | null;
  // False when nothing in the cart ships (digital/service lines): no rates, and checkout charges no shipping.
  requiresShipping: boolean;
  shipments: CartShipmentDto[];
};
export type ShippingDestinationInput = { name: string; line1: string; city: string; postcode: string; country: string };

/**
 * Shipping rates for THIS cart (ADR-0080): Ordering builds the parcels and origins from the cart's lines on the server
 * and Fulfillment records every rate, tied to the cart's contents. The storefront sends only the destination — there is
 * no origin or parcel to send. Cookie-keyed like the rest of /cart; null on any non-OK answer.
 */
export async function getCartShippingQuotes(
  storefrontId: string | null,
  destination: ShippingDestinationInput,
): Promise<CartShippingQuoteDto | null> {
  const response = await gatewayFetch(`/api/ordering/cart/shipping-quotes`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ storefrontId, destination }),
    cache: "no-store",
  });
  if (!response.ok) return null;
  return (await response.json()) as CartShippingQuoteDto;
}

export async function getOrderStatus(orderId: string): Promise<string | null> {
  const response = await gatewayFetch(`/api/ordering/orders/${orderId}/status`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as { status: string }).status : null;
}

export type OrderSummaryDto = { id: string; status: string; grossMinor: number; currency: string; createdAt: string };

export type OrderPage = { orders: OrderSummaryDto[]; nextCursor: string | null };

// One page (50, newest first) of the signed-in customer's orders; pass the previous page's nextCursor for the next
// (keyset paging, ADR-0103 — the cursor travels in the X-Next-Cursor response header).
export async function getMyOrders(cursor?: string): Promise<OrderPage> {
  const qs = cursor ? `?cursor=${encodeURIComponent(cursor)}` : "";
  const response = await gatewayFetch(`/api/ordering/orders${qs}`, { cache: "no-store" });
  if (!response.ok) return { orders: [], nextCursor: null };
  return { orders: (await response.json()) as OrderSummaryDto[], nextCursor: response.headers.get("X-Next-Cursor") };
}

export type Entitlement = {
  id: string;
  orderId: string;
  productId: string;
  variantId: string | null;
  type: string;
  status: string;
  startsAt: string;
  expiresAt: string | null;
};

/** The signed-in customer's digital access grants — "my access" (mt7_6). Empty on any gateway hiccup. */
export async function getMyEntitlements(): Promise<Entitlement[]> {
  const response = await gatewayFetch(`/api/entitlement/me/entitlements`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as Entitlement[]) : [];
}

export type OrderLineDetail = {
  productId: string; variantId: string | null; variantSku: string | null; title: string;
  unitPriceMinor: number; discountMinor: number; quantity: number; fulfilmentType: string; billingMode: string;
};
export type OrderShippingAddress = { name: string; line1: string; city: string; postcode: string; country: string };
export type OrderBillingAddress = { name: string; line1: string; city: string; region: string | null; postcode: string; country: string };
export type OrderBuyer = { companyName: string; taxId: string | null; taxIdScheme: number | null; taxIdJurisdiction: string | null };
export type OrderDetail = {
  id: string; status: string; email: string;
  netMinor: number; shippingMinor: number; discountMinor: number; taxMinor: number; grossMinor: number; currency: string;
  createdAt: string; lines: OrderLineDetail[];
  publicOrderNumber: number; paymentOption: string; paymentInstrumentSummary: string | null; paymentProvider: string;
  partiallyRefunded: boolean; disputed: boolean; shippingAddress: OrderShippingAddress | null;
  // ADR-0063 P3: the bill-to address (null on an order placed before P3) and the business-purchase block (null for
  // a consumer purchase). taxIdScheme is the NUMERIC TaxIdScheme (lib/tax-id-scheme.ts).
  billingAddress?: OrderBillingAddress | null;
  buyer?: OrderBuyer | null;
};

// The signed-in customer's own order, full detail (addresses, payment, items, amount breakdown).
export async function getMyOrder(orderId: string): Promise<OrderDetail | null> {
  const response = await gatewayFetch(`/api/ordering/orders/${orderId}`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as OrderDetail) : null;
}

// refundableAmountMinor is what those `quantity` units are actually worth back (list value less the
// line's share of the order discount) — the number to SHOW, so shown == refunded (rma_disc).
export type RefundableLine = { productId: string; title: string; unitPriceMinor: number; quantity: number; refundableAmountMinor: number };
export type RefundableOrder = { orderId: string; grossMinor: number; currency: string; lines: RefundableLine[] };

export async function getRefundableOrder(orderId: string): Promise<RefundableOrder | null> {
  const response = await gatewayFetch(`/api/support/orders/${orderId}/lines`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as RefundableOrder) : null;
}

export type ProductReviewReply = { id: string; authorName: string; message: string; createdAt: string };
// rating is null for a comment (top-level, no stars); replies hang off a top-level review/comment.
export type ProductReview = { id: string; authorName: string; rating: number | null; comment: string | null; createdAt: string; replies: ProductReviewReply[] };
export type ReviewSummary = { productId: string; average: number; count: number; items: ProductReview[] };

// Public — everyone (incl. guests) sees a product's ratings & reviews.
export async function getProductReviews(productId: string): Promise<ReviewSummary> {
  const response = await gatewayFetch(`/api/catalog/products/${productId}/reviews`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as ReviewSummary) : { productId, average: 0, count: 0, items: [] };
}

export type TicketMessage = { author: string; body: string; createdAt: string };
export type TicketAttachment = { id: string; fileName: string; contentType: string; sizeBytes: number };
export type OrderTicket = { id: string; orderId: string; email: string; reason: string; status: string; createdAt: string; messages: TicketMessage[]; attachments: TicketAttachment[] };

// The signed-in customer's support tickets for one order — their "history chat" per request.
export async function getOrderTickets(orderId: string): Promise<OrderTicket[]> {
  const response = await gatewayFetch(`/api/support/tickets/by-order/${orderId}`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as OrderTicket[]) : [];
}

export type CustomerRmaLine = { productId: string; title: string; quantity: number; unitPriceMinor: number; refundAmountMinor: number };
// state is the RMA saga state: Requested | AwaitingReturn | RefundPending | Denied | RefundIssued |
// RefundFailed (Payments could not execute it — rma_disc).
export type CustomerRma = {
  id: string;
  amountMinor: number;
  currency: string;
  reason: string;
  state: string;
  createdAt: string;
  lines: CustomerRmaLine[];
};

// The signed-in customer's refund/return requests for one order, with their live lifecycle status.
export async function getOrderRefunds(orderId: string): Promise<CustomerRma[]> {
  const response = await gatewayFetch(`/api/support/tickets/rmas/by-order/${orderId}`, { cache: "no-store" });
  return response.ok ? ((await response.json()) as CustomerRma[]) : [];
}
