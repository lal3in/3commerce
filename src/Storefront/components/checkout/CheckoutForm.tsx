"use client";

import { useActionState, useEffect, useRef, useState, useTransition, type ReactNode } from "react";
import { useRouter } from "next/navigation";
import { useTranslations } from "next-intl";
import { quoteCheckoutShipping, submitCheckout, summaryForShippingRate, updateCartQuantity, type CheckoutState, type ShippingRate } from "@/lib/cart-actions";
import { PromotionBasis } from "@/lib/promotion-basis";
import type { AddressDto, AppliedPromotionDto, CartDto, CartSummaryDto, ProfileDto, SavedPaymentMethodDto } from "@/lib/gateway";
import { formatMoney } from "@/lib/money";
import { COUNTRIES, COMMON_COUNTRIES, regionLabel } from "@/lib/countries";
import { businessFieldErrorKey } from "@/lib/tax-id-scheme";
import { BusinessPurchase } from "@/components/checkout/BusinessPurchase";

interface CheckoutFormProps {
  cart: CartDto;
  profile: ProfileDto | null;
  addresses: AddressDto[];
  paymentMethods: SavedPaymentMethodDto[];
  // This storefront's configured tax rate in basis points (1000 = 10%); drives the tax line.
  taxRateBasisPoints: number;
  // ADR-0038: inclusive regimes (AU GST / EU VAT) — prices already contain the tax; it is shown
  // informationally and NOT added to the total. Exclusive regimes add it.
  taxInclusive: boolean;
  // Ship-to allowlist (ISO 3166-1 alpha-2). Empty = worldwide. Restricts the SHIPPING country picker
  // (a billing address is a card's address, not a shipment destination, so it stays unrestricted).
  shipToCountries: string[];
  // Storefront-wide discount in basis points (1000 = 10%; 0 = none). Deducted from the items' subtotal
  // only — never shipping, never tax — the same math Ordering charges at checkout (shown == charged).
  discountBps: number;
  // The OFFER-RESOLVED item subtotal from Ordering's /cart/summary (falling back to the cart's add-time
  // catalog subtotal when the summary is unavailable). Every money line below sits on this basis so the
  // estimate adds up and matches what checkout charges (ADR-0047 shown == charged).
  subtotalMinor: number;
  // Threshold promotions (ADR-0051), decided server-side by Ordering's shared PromotionEvaluator — never
  // recomputed here. The discount is deducted from the items' subtotal alongside the storefront-wide one.
  promotionDiscountMinor: number;
  // What the recurring lines cost per period after the first (ADR-0057); taxAdded = exclusive store, tax goes on top.
  renewals: { billingPeriod: number; amountMinor: number; taxAdded?: boolean }[];
  appliedPromotions: AppliedPromotionDto[];
  // A promotion granted free shipping: the shipping line shows free and contributes nothing to the tax base.
  freeShippingApplied: boolean;
  // How settled that decision is when the page first renders (ADR-0051). Provisional = no address yet, so
  // a free-shipping promotion is still racing a cash discount; picking a rate below resolves it.
  promotionBasis: PromotionBasis;
  // The coupon code Ordering VALIDATED for this cart (ADR-0052), or null. Only a validated code is posted
  // with the checkout: a refused one is shown as its reason on the coupon box and left out, so the charge
  // always equals the total rendered here.
  appliedCouponCode: string | null;
  // What checkout charges for shipping when no carrier rate is selected (ADR-0071): the cart currency's flat fallback
  // in its minor units, or null when that currency has none (a quoted rate is then required).
  flatShippingMinor: number | null;
  // This checkout's Idempotency-Key base (ADR-0074), minted per page render on the server. The form posts it with the
  // attempt counter the action returns, so a double click or a retry after a timeout never charges twice.
  idempotencyKey: string;
}

// Wire values are fixed; the visible label comes from the `checkout.methods.*` catalog (i18n_1).
const PAYMENT_OPTIONS = [
  { value: "CreditCard", labelKey: "creditCard", icon: <CardIcon /> },
  { value: "Stripe", labelKey: "stripe", icon: <StripeIcon /> },
  { value: "ApplePay", labelKey: "applePay", icon: <ApplePayIcon /> },
  { value: "GooglePay", labelKey: "googlePay", icon: <GooglePayIcon /> },
  { value: "PayPal", labelKey: "payPal", icon: <PayPalIcon /> },
];

export function CheckoutForm({ cart, profile, addresses, paymentMethods, taxRateBasisPoints, taxInclusive, shipToCountries, discountBps, subtotalMinor, promotionDiscountMinor, appliedPromotions, freeShippingApplied, promotionBasis, appliedCouponCode, renewals, flatShippingMinor, idempotencyKey }: CheckoutFormProps) {
  const t = useTranslations("checkout");
  const [state, action, pending] = useActionState<CheckoutState, FormData>(submitCheckout, {});
  const businessError = businessFieldErrorKey(state.field);
  const [shippingId, setShippingId] = useState(defaultAddress(addresses, "Shipping")?.id ?? "new");
  // mem_2: a saved card carries its own billing address. While the shopper pays with such a card, billing offers a
  // "Billing address of <card>" choice — preselected — that fills the bill-to fields from it (still editable; the
  // order keeps what is posted). The card select is uncontrolled (defaultValue), so its choice is mirrored here.
  const defaultCardId = profile ? (paymentMethods.find((method) => method.isDefault)?.id ?? "new") : "new";
  const [savedCardId, setSavedCardId] = useState(defaultCardId);
  const initialBillingId = defaultAddress(addresses, "Billing")?.id ?? "same";
  const [billingId, setBillingId] = useState(
    paymentMethods.find((method) => method.id === defaultCardId)?.billingAddress ? "card" : initialBillingId);
  const [shippingRates, setShippingRates] = useState<ShippingRate[]>([]);
  const [selectedRate, setSelectedRate] = useState<ShippingRate | null>(null);
  // The promotion verdict currently on screen (ADR-0054). The SERVER's verdict is the baseline; picking a
  // different shipping option overrides it, because a free-shipping promotion is worth exactly the rate it
  // waives and choosing express can legitimately hand the contest to a different promotion — this page
  // must show the winner checkout will apply, not the one that won at a rate the shopper has since changed.
  const serverVerdict = {
    discountMinor: promotionDiscountMinor,
    applied: appliedPromotions,
    freeShipping: freeShippingApplied,
    basis: promotionBasis,
  };
  const [override, setOverride] = useState<typeof serverVerdict | null>(null);
  // Applying or removing a coupon re-renders this route with a NEW server verdict but does NOT remount
  // the component (App Router reconciles it in place), so a stale override would survive and keep showing
  // a promotion the server has just dropped. Reset it during render whenever the server's verdict changes
  // — React's documented "adjusting state when a prop changes" pattern, cheaper than an effect.
  const serverKey = [
    promotionDiscountMinor, freeShippingApplied, promotionBasis, appliedCouponCode ?? "",
    appliedPromotions.map((p) => p.promotionId).join(","),
  ].join("|");
  const [lastServerKey, setLastServerKey] = useState(serverKey);
  if (serverKey !== lastServerKey) {
    setLastServerKey(serverKey);
    setOverride(null);
  }

  const promotion = override ?? serverVerdict;
  // Only the starter is needed: the re-price is a local server action and the previous verdict stays
  // on screen until it returns, so there is no pending state to render.
  const [, startReprice] = useTransition();
  // "Collect at warehouse": the shopper collects from the fulfilling supplier's warehouse instead of
  // carrier delivery — no carrier, zero shipping. Eligibility (a warehouse-fulfilled line) is enforced
  // server-side at checkout, which rejects an ineligible cart so the shopper falls back to a shipped rate.
  const [collect, setCollect] = useState(false);
  const [quoteError, setQuoteError] = useState<string | null>(null);
  // Rates were asked for and none can be charged in this cart's currency (ADR-0071): the flat fallback applies.
  const [noCarrierRate, setNoCarrierRate] = useState(false);
  const [paymentOption, setPaymentOption] = useState("CreditCard");
  const paymentGroupRef = useRef<HTMLDivElement>(null);
  const [quoting, startQuote] = useTransition();
  // A quote prices THIS cart's parcels (ADR-0080): checkout refuses a rate quoted before a line or a unit changed. The
  // quantity buttons re-render the page in place, so drop the rates whenever the cart's contents change — the shopper
  // gets rates again for what they are actually buying.
  const contentsKey = cart.items.map((item) => `${item.productId}:${item.variantId ?? ""}:${item.quantity}`).join("|");
  const [lastContentsKey, setLastContentsKey] = useState(contentsKey);
  if (contentsKey !== lastContentsKey) {
    setLastContentsKey(contentsKey);
    setShippingRates([]);
    setSelectedRate(null);
    setNoCarrierRate(false);
  }

  // pay_6: the payment radios are uncontrolled (defaultChecked) and visually hidden, so a click
  // that lands BEFORE hydration still checks the native radio — but React state (which drives the
  // selected border and the card-entry fields) never hears about it. Adopt whatever the DOM says
  // is checked once we mount, so pre-hydration clicks are not silently lost.
  useEffect(() => {
    const checked = paymentGroupRef.current?.querySelector<HTMLInputElement>('input[name="paymentOption"]:checked');
    if (checked) setPaymentOption((current) => (checked.value === current ? current : checked.value));
  }, []);
  // React resets the form after every action, putting the uncontrolled card select back on the default card —
  // follow it, so the billing choice derived from the card matches what is on screen.
  useEffect(() => {
    const form = paymentGroupRef.current?.closest("form");
    if (!form) return;
    const reset = () => setSavedCardId(defaultCardId);
    form.addEventListener("reset", reset);
    return () => form.removeEventListener("reset", reset);
  }, [defaultCardId]);
  const chosenCard = profile && paymentOption === "CreditCard"
    ? paymentMethods.find((method) => method.id === savedCardId)
    : undefined;
  const cardBilling = chosenCard?.billingAddress ?? null;
  // The card's choice exists only while the chosen card has an address; otherwise billing falls back.
  const effectiveBillingId = billingId === "card" && !cardBilling ? initialBillingId : billingId;
  const chooseSavedCard = (id: string) => {
    setSavedCardId(id);
    if (paymentMethods.find((method) => method.id === id)?.billingAddress) setBillingId("card");
  };
  const shipping = addresses.find((address) => address.id === shippingId);
  const billing = effectiveBillingId === "card" ? (cardBilling ?? undefined) : addresses.find((address) => address.id === effectiveBillingId);
  const name = profile ? [profile.firstName, profile.lastName].filter(Boolean).join(" ") : "";
  // Tax from the storefront's configured rate — the same math Ordering charges (ADR-0038):
  // inclusive regimes extract the contained portion; exclusive regimes add on goods + shipping.
  // Collect-at-warehouse already yields 0; a free-shipping promotion zeroes whatever rate remains, so
  // the two never double-handle each other.
  // No selected rate after a quote → checkout charges the currency's flat fallback, so that is what is shown.
  const fallbackShippingMinor = noCarrierRate ? (flatShippingMinor ?? 0) : 0;
  const shippingShownMinor = collect || promotion.freeShipping ? 0 : (selectedRate?.amountMinor ?? fallbackShippingMinor);
  const shippingMinorForTax = shippingShownMinor;
  // Storefront-wide discount: deducted from the ITEMS' subtotal only (never shipping, never tax), applied
  // after the per-line offer/catalog price the shopper already sees. Capped at the subtotal. The tax base
  // then follows the DISCOUNTED goods — matching the proportional discount Ordering charges at checkout.
  const storefrontDiscountMinor = discountBps > 0
    ? Math.min(Math.round(subtotalMinor * discountBps / 10000), subtotalMinor)
    : 0;
  // The promotion discount is subtracted BEFORE the tax base, exactly as Ordering charges it, so the
  // estimate shown here matches the charge. The pair is capped at the subtotal (goods never go negative).
  const totalItemDiscountMinor = Math.min(storefrontDiscountMinor + promotion.discountMinor, subtotalMinor);
  const discountedSubtotalMinor = subtotalMinor - totalItemDiscountMinor;
  const taxBaseMinor = discountedSubtotalMinor + shippingMinorForTax;
  const estimatedTaxMinor = taxInclusive
    ? Math.round(taxBaseMinor * taxRateBasisPoints / (10000 + taxRateBasisPoints))
    : Math.round(taxBaseMinor * taxRateBasisPoints / 10000);

  const quoteShipping = (form: HTMLFormElement) => {
    startQuote(async () => {
      setQuoteError(null);
      const result = await quoteCheckoutShipping(new FormData(form), cart.currency, flatShippingMinor);
      if (result.error) {
        setShippingRates([]);
        setSelectedRate(null);
        setNoCarrierRate(false);
        setQuoteError(result.error);
        return;
      }
      // Only rates recorded in the cart's currency come back (ADR-0071) — checkout charges no other. A cart where nothing
      // ships has no rates and pays no shipping (not the flat fallback).
      const rates = result.rates ?? [];
      setShippingRates(rates);
      setSelectedRate(rates[0] ?? null);
      setNoCarrierRate(rates.length === 0 && result.requiresShipping !== false);
      // The quote also re-prices the cart on the rate about to be preselected, so the promotion rows and
      // the totals settle in the same round trip the address did.
      adopt(result.summary ?? null);
    });
  };

  // Re-price on the newly chosen rate. A failed refresh leaves the previous verdict in place rather than
  // blanking the totals; the charge is authoritative either way and checkout re-decides server-side.
  const adopt = (summary: CartSummaryDto | null) => {
    if (!summary) return;
    setOverride({
      discountMinor: summary.promotionDiscountMinor,
      applied: summary.appliedPromotions,
      freeShipping: summary.freeShippingApplied,
      basis: summary.basis,
    });
  };

  const chooseRate = (rate: ShippingRate, country: string) => {
    setSelectedRate(rate);
    startReprice(async () => adopt(await summaryForShippingRate(rate.amountMinor, country, appliedCouponCode)));
  };

  return (
    <form action={action} className="space-y-6">
      {/* One key per checkout (ADR-0074): the same while an answer said "retry", a new one after any other answer. */}
      <input type="hidden" name="checkoutKey" value={`${idempotencyKey}:${state.attempt ?? 0}`} />
      {/* Rides the POST so Ordering charges the same coupon it priced. The apply/remove UI is its own
          GET form on the page (forms cannot nest), which is why this is a hidden field. */}
      {appliedCouponCode && <input type="hidden" name="couponCode" value={appliedCouponCode} />}
      {state.error && (
        <p role="alert" className="rounded bg-red-50 text-red-700 px-3 py-2 text-sm">
          {/* A refused business block names its field: explain it in the shopper's language (ADR-0063 P3). */}
          {businessError ? t(`business.errors.${businessError}`) : state.error}
        </p>
      )}

      <section className="rounded-md border border-neutral-200 p-4 space-y-3">
        <h2 className="font-medium">{t("reviewItems")}</h2>
        <ul className="divide-y divide-neutral-100">
          {cart.items.map((item) => (
            <CheckoutLine key={`${item.productId}:${item.variantId ?? "default"}`} item={item} />
          ))}
        </ul>
        <div className="space-y-1 border-t border-neutral-100 pt-3 text-sm">
          <Row label={t("subtotal")} value={formatMoney(subtotalMinor, cart.currency)} />
          {storefrontDiscountMinor > 0 && (
            <Row
              label={t("discount", { percent: formatRate(discountBps) })}
              value={`−${formatMoney(storefrontDiscountMinor, cart.currency)}`}
            />
          )}
          {promotion.applied.map((applied) => (
            <Row
              key={applied.promotionId}
              label={t("promotion", { name: applied.name })}
              value={`−${formatMoney(applied.discountMinor, cart.currency)}`}
            />
          ))}
          {promotion.basis === PromotionBasis.Provisional && (
            <Row label={t("freeShippingMaybe")} value="?" muted />
          )}
          <Row
            label={t("shipping")}
            value={
              collect
                ? t("collectFree")
                : promotion.freeShipping
                  ? t("freeShipping")
                  : selectedRate
                    ? formatMoney(selectedRate.amountMinor, cart.currency)
                    : noCarrierRate && flatShippingMinor !== null
                      ? formatMoney(flatShippingMinor, cart.currency)
                      : t("chooseRate")
            }
            muted={!collect && !promotion.freeShipping && !selectedRate && !(noCarrierRate && flatShippingMinor !== null)}
          />
          <Row
            label={taxInclusive ? t("includesTax", { percent: formatRate(taxRateBasisPoints) }) : t("taxAdded")}
            value={formatMoney(estimatedTaxMinor, cart.currency)}
            muted={estimatedTaxMinor === 0 || taxInclusive}
          />
          {renewals.map((renewal) => (
            <Row
              key={renewal.billingPeriod}
              testId={`renewal-${renewal.billingPeriod}`}
              label={t(renewal.billingPeriod === 3 ? "renewsYearly" : "renewsMonthly")}
              // Exclusive store: the renewal is charged this amount PLUS the rate in force at the renewal, the way the
              // "Tax (added)" line above adds it to today's total — so it reads "+ tax", never a bare figure.
              value={renewal.taxAdded
                ? t("renewalPlusTax", { amount: formatMoney(renewal.amountMinor, cart.currency) })
                : formatMoney(renewal.amountMinor, cart.currency)}
              muted
            />
          ))}
        </div>
      </section>

      <section className="rounded-md border border-neutral-200 p-4 space-y-3">
        <h2 className="font-medium">{t("contact")}</h2>
        {profile ? (
          <>
            <p className="text-sm text-neutral-600">{t("signedInAs", { email: profile.email })}</p>
            <input type="hidden" name="email" value={profile.email} />
          </>
        ) : (
          <Field name="email" label={t("email")} type="email" autoComplete="email" required title={t("tips.email")} />
        )}
      </section>

      <section className="rounded-md border border-neutral-200 p-4 space-y-3">
        <h2 className="font-medium">{t("shippingAddress")}</h2>
        {addresses.length > 0 && (
          <AddressSelect
            id="shippingAddressId"
            label={t("savedShippingAddress")}
            title={t("tips.savedShippingAddress")}
            value={shippingId}
            addresses={addresses.filter((address) => canUse(address, "Shipping"))}
            includeSame={false}
            onChange={setShippingId}
          />
        )}
        <AddressFields key={`shipping-${shippingId}`} prefix="shipping" defaults={shipping} fallbackName={name} allowedCountries={shipToCountries} offerSave={Boolean(profile) && shippingId === "new"} />
      </section>

      <section className="rounded-md border border-neutral-200 p-4 space-y-3">
        <h2 className="font-medium">{t("shippingMethod")}</h2>
        <label
          title={t("tips.collectAtWarehouse")}
          className="flex items-center gap-2 rounded border border-neutral-200 p-3 text-sm"
        >
          <input
            type="checkbox"
            checked={collect}
            onChange={(event) => setCollect(event.target.checked)}
            title={t("tips.collectAtWarehouse")}
          />
          <span>{t("collectAtWarehouse")}</span>
        </label>
        {collect && <p className="text-sm text-neutral-600">{t("collectAtWarehouseNote")}</p>}
        {collect && <input type="hidden" name="collectAtWarehouse" value="true" />}
        {!collect && (
        <button
          type="button"
          disabled={quoting}
          title={t("tips.getRates")}
          onClick={(event) => quoteShipping(event.currentTarget.form!)}
          className="rounded-md border border-neutral-300 px-3 py-2 text-sm disabled:opacity-50"
        >
          {quoting ? t("gettingRates") : t("getRates")}
        </button>
        )}
        {!collect && quoteError && <p className="text-sm text-red-700">{quoteError}</p>}
        {!collect && noCarrierRate && (
          flatShippingMinor !== null ? (
            <p className="text-sm text-neutral-600" data-testid="standard-shipping-fallback">
              {t("standardShippingFallback", { amount: formatMoney(flatShippingMinor, cart.currency) })}
            </p>
          ) : (
            <p className="text-sm text-red-700">{t("noShippingRate", { currency: cart.currency })}</p>
          )
        )}
        {!collect && shippingRates.length > 0 && (
          <div className="space-y-2" role="radiogroup" aria-label={t("shippingRateChoice")}>
            {shippingRates.map((rate) => (
              <label
                key={`${rate.carrier}:${rate.service}`}
                title={t("tips.shippingRateChoice")}
                className="flex items-center justify-between gap-3 rounded border border-neutral-200 p-3 text-sm"
              >
                <span className="flex items-center gap-2">
                  <input
                    type="radio"
                    name="shippingRateChoice"
                    title={t("tips.shippingRateChoice")}
                    checked={selectedRate?.service === rate.service && selectedRate.carrier === rate.carrier}
                    onChange={(event) => chooseRate(rate, String(new FormData(event.currentTarget.form!).get("shippingCountry") || ""))}
                  />
                  <span>{t("rateOption", { service: rate.serviceName, days: rate.estimatedDays })}</span>
                </span>
                <span>{formatMoney(rate.amountMinor, cart.currency)}</span>
              </label>
            ))}
          </div>
        )}
        {!collect && selectedRate && (
          <>
            {/* The recorded quote, never the amount (ADR-0071): checkout charges what Fulfillment recorded. */}
            <input type="hidden" name="selectedShippingQuoteId" value={selectedRate.quoteId} />
            <input type="hidden" name="selectedShippingService" value={selectedRate.service} />
          </>
        )}
      </section>

      <section className="rounded-md border border-neutral-200 p-4 space-y-3">
        <h2 className="font-medium">{t("payment")}</h2>
        <div ref={paymentGroupRef} className="flex flex-wrap gap-2" role="radiogroup" aria-label={t("paymentOptions")}>
          {PAYMENT_OPTIONS.map((option) => {
            const selected = paymentOption === option.value;
            const label = t(`methods.${option.labelKey}`);
            return (
              <label
                key={option.value}
                title={`${label} — ${t("tips.paymentOption")}`}
                aria-label={label}
                data-selected={selected || undefined}
                className={selected
                  ? "flex h-11 min-w-20 cursor-pointer items-center justify-center rounded-md border-2 border-neutral-900 bg-white px-3 shadow-sm has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-neutral-500 has-[:focus-visible]:ring-offset-1"
                  : "flex h-11 min-w-20 cursor-pointer items-center justify-center rounded-md border border-neutral-200 bg-white px-3 hover:border-neutral-400 has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-neutral-500 has-[:focus-visible]:ring-offset-1"}
              >
                <input
                  type="radio"
                  name="paymentOption"
                  value={option.value}
                  defaultChecked={option.value === "CreditCard"}
                  onChange={() => setPaymentOption(option.value)}
                  // click (unlike change) also fires when the radio is ALREADY checked — e.g. after a
                  // pre-hydration click checked it natively — so re-clicking a tile always resyncs
                  // the React-driven selected styling instead of "doing nothing" (pay_6).
                  onClick={() => setPaymentOption(option.value)}
                  className="sr-only"
                />
                {option.icon}
                <span className="sr-only">{label}</span>
              </label>
            );
          })}
        </div>
        {profile && paymentMethods.length > 0 && paymentOption === "CreditCard" && (
          <label htmlFor="savedPaymentMethodId" className="block text-sm font-medium" title={t("tips.savedCard")}>
            {t("savedCard")}
            <select
              id="savedPaymentMethodId"
              name="savedPaymentMethodId"
              title={t("tips.savedCard")}
              defaultValue={defaultCardId}
              onChange={(event) => chooseSavedCard(event.currentTarget.value)}
              className="mt-1 w-full rounded-md border border-neutral-300 px-3 py-2 text-sm"
            >
              <option value="new">{t("newCard")}</option>
              {paymentMethods.map((method) => (
                <option key={method.id} value={method.id}>
                  {t(method.isDefault ? "savedCardOptionDefault" : "savedCardOption", {
                    brand: method.brand.toUpperCase(),
                    last4: method.last4,
                    expMonth: method.expMonth,
                    expYear: method.expYear,
                  })}
                </option>
              ))}
            </select>
          </label>
        )}
        {paymentOption === "CreditCard" && (
          <div className="space-y-3 rounded-md bg-neutral-50 p-3">
            <Field name="paymentCardNumber" label={t("cardNumber")} autoComplete="cc-number" title={t("tips.cardNumber")} />
            <div className="grid grid-cols-2 gap-3">
              <Field name="paymentExpiry" label={t("expiry")} autoComplete="cc-exp" title={t("tips.expiry")} />
              <Field name="paymentCvv" label={t("cvv")} autoComplete="cc-csc" title={t("tips.cvv")} />
            </div>
          </div>
        )}
        {profile && paymentOption === "CreditCard" && (
          <label className="flex items-center gap-2 text-sm text-neutral-700" title={t("tips.saveCard")}>
            <input name="savePaymentMethod" type="checkbox" className="h-4 w-4" title={t("tips.saveCard")} />
            {t("saveCard")}
          </label>
        )}
        {!profile && <p className="text-sm text-neutral-500">{t("guestPaymentNote")}</p>}
        <p className="text-xs text-neutral-500">{t("providerNote")}</p>
      </section>

      <section className="rounded-md border border-neutral-200 p-4 space-y-3">
        <h2 className="font-medium">{t("billingAddress")}</h2>
        <AddressSelect
          id="billingAddressId"
          label={t("billingAddress")}
          title={t("tips.billingAddress")}
          value={effectiveBillingId}
          addresses={addresses.filter((address) => canUse(address, "Billing"))}
          includeSame
          extraOption={chosenCard && cardBilling ? {
            value: "card",
            label: t("cardBillingOption", { brand: chosenCard.brand.toUpperCase(), last4: chosenCard.last4 }),
          } : undefined}
          onChange={setBillingId}
        />
        {effectiveBillingId === "card" && (
          <p className="text-sm text-neutral-500" data-testid="card-billing-note">{t("cardBillingNote")}</p>
        )}
        {effectiveBillingId !== "same" && (
          <AddressFields
            key={effectiveBillingId === "card" ? `billing-card-${savedCardId}` : `billing-${effectiveBillingId}`}
            prefix="billing"
            defaults={billing}
            fallbackName={name}
            offerSave={Boolean(profile) && (effectiveBillingId === "new" || effectiveBillingId === "card")}
          />
        )}
        {effectiveBillingId === "same" && <p className="text-sm text-neutral-500">{t("usingShippingForBilling")}</p>}
      </section>

      <BusinessPurchase errorField={state.field} defaults={profile?.businessIdentity ?? null} />

      <button
        type="submit"
        disabled={pending || cart.items.length === 0}
        title={t("tips.placeOrder")}
        className="w-full rounded-md bg-neutral-900 text-white py-3 text-sm font-medium disabled:opacity-50"
      >
        {pending ? t("authorizing") : t("placeOrder")}
      </button>
    </form>
  );
}

// 1000 bp → "10", 825 bp → "8.25" (the catalog string supplies the % sign and word order).
function formatRate(basisPoints: number): string {
  return (basisPoints / 100).toFixed(basisPoints % 100 === 0 ? 0 : 2);
}

function CheckoutLine({ item }: { item: CartDto["items"][number] }) {
  const t = useTranslations("checkout");
  const [updating, start] = useTransition();
  const router = useRouter();
  const changeQuantity = (quantity: number) => {
    start(async () => {
      await updateCartQuantity(item.productId, item.variantId, quantity);
      router.refresh();
    });
  };
  return (
    <li className="py-3 text-sm">
      <div className="flex items-start justify-between gap-3">
        <div>
          <p className="font-medium">{item.title}</p>
          {item.variantSku && <p className="text-xs text-neutral-500">{t("variant", { sku: item.variantSku })}</p>}
          <p className="text-neutral-500">{t("each", { price: formatMoney(item.unitPriceMinor, item.currency) })}</p>
        </div>
        <div className="flex items-center gap-2" aria-label={t("quantityFor", { title: item.title })} title={t("tips.quantity")}>
          <button
            type="button"
            disabled={updating}
            onClick={() => changeQuantity(item.quantity - 1)}
            className="h-8 w-8 rounded border border-neutral-300 disabled:opacity-50"
            aria-label={t("decreaseQuantity")}
            title={t("decreaseQuantity")}
          >
            −
          </button>
          <span className="min-w-6 text-center">{item.quantity}</span>
          <button
            type="button"
            disabled={updating}
            onClick={() => changeQuantity(item.quantity + 1)}
            className="h-8 w-8 rounded border border-neutral-300 disabled:opacity-50"
            aria-label={t("increaseQuantity")}
            title={t("increaseQuantity")}
          >
            +
          </button>
        </div>
      </div>
    </li>
  );
}

// What an address form is prefilled from: a saved address-book entry or a saved card's billing address (mem_2).
type AddressDefaults = Pick<AddressDto, "name" | "line1" | "city" | "region" | "postcode" | "country">;

function AddressFields({ prefix, defaults, fallbackName, allowedCountries = [], offerSave = false }: {
  prefix: "shipping" | "billing";
  defaults?: AddressDefaults;
  fallbackName: string;
  allowedCountries?: string[];
  // mem_2: a signed-in shopper entering an address that is not in their address book can save it there.
  offerSave?: boolean;
}) {
  const t = useTranslations("checkout");
  // Country is controlled so the region field's label adapts to the selected country (State/Province/…).
  // When an allowlist is set, the initial value must be a member of it (a saved default outside the
  // allowlist would otherwise pre-select an un-shippable country).
  const inAllowlist = (c: string) => allowedCountries.length === 0 || allowedCountries.includes(c);
  const initialCountry = defaults?.country && inAllowlist(defaults.country) ? defaults.country : (allowedCountries[0] ?? defaults?.country ?? "AU");
  const [country, setCountry] = useState(initialCountry);
  return (
    <div className="space-y-3">
      <Field name={`${prefix}Name`} label={t("fullName")} autoComplete="name" defaultValue={defaults?.name ?? fallbackName} required title={t("tips.fullName")} />
      <Field name={`${prefix}Line1`} label={t("address")} autoComplete="address-line1" defaultValue={defaults?.line1 ?? ""} required title={t("tips.address")} />
      <div className="grid grid-cols-2 gap-3">
        <Field name={`${prefix}City`} label={t("city")} autoComplete="address-level2" defaultValue={defaults?.city ?? ""} required title={t("tips.city")} />
        <Field name={`${prefix}Region`} label={regionLabel(country)} autoComplete="address-level1" defaultValue={defaults?.region ?? ""} title={regionLabel(country)} />
      </div>
      <div className="grid grid-cols-2 gap-3">
        <Field name={`${prefix}Postcode`} label={t("postcode")} autoComplete="postal-code" defaultValue={defaults?.postcode ?? ""} required title={t("tips.postcode")} />
        <CountryField name={`${prefix}Country`} label={t("country")} value={country} onChange={setCountry} title={t("tips.country")} allowedCountries={allowedCountries} />
      </div>
      {offerSave && (
        <label className="flex items-center gap-2 text-sm text-neutral-700" title={t("tips.saveAddressToAccount")}>
          <input name={`${prefix}SaveToAccount`} type="checkbox" className="h-4 w-4" title={t("tips.saveAddressToAccount")} />
          {t("saveAddressToAccount")}
        </label>
      )}
    </div>
  );
}

function CountryField({ name, label, value, onChange, title, allowedCountries = [] }: { name: string; label: string; value: string; onChange: (v: string) => void; title: string; allowedCountries?: string[] }) {
  const countryName = (c: string) => COUNTRIES.find((x) => x.code === c)?.name ?? c;
  // A non-empty allowlist collapses the picker to exactly the countries this storefront ships to.
  const restricted = allowedCountries.length > 0;
  return (
    <div>
      <label htmlFor={name} className="block text-sm font-medium" title={title}>{label}</label>
      <select
        id={name}
        name={name}
        value={value}
        required
        autoComplete="country"
        title={title}
        aria-describedby={`${name}-tip`}
        onChange={(e) => onChange(e.currentTarget.value)}
        className="mt-1 w-full rounded-md border border-neutral-300 px-3 py-2 text-sm"
      >
        {restricted ? (
          allowedCountries.map((c) => <option key={c} value={c}>{countryName(c)}</option>)
        ) : (
          <>
            <optgroup label="Common">
              {COMMON_COUNTRIES.map((c) => <option key={`c-${c}`} value={c}>{countryName(c)}</option>)}
            </optgroup>
            <optgroup label="All countries">
              {COUNTRIES.map((c) => <option key={c.code} value={c.code}>{c.name}</option>)}
            </optgroup>
          </>
        )}
      </select>
      <span id={`${name}-tip`} className="sr-only">{title}</span>
    </div>
  );
}

function AddressSelect({ id, label, title, value, addresses, includeSame, extraOption, onChange }: {
  id: string;
  label: string;
  title: string;
  value: string;
  addresses: AddressDto[];
  includeSame: boolean;
  // mem_2: the chosen saved card's own billing address, offered right after "Same as shipping".
  extraOption?: { value: string; label: string };
  onChange: (value: string) => void;
}) {
  const t = useTranslations("checkout");
  return (
    <label htmlFor={id} className="block text-sm font-medium" title={title}>
      {label}
      <select
        id={id}
        value={value}
        title={title}
        aria-describedby={`${id}-tip`}
        onChange={(event) => onChange(event.target.value)}
        className="mt-1 w-full rounded-md border border-neutral-300 px-3 py-2 text-sm"
      >
        {includeSame && <option value="same">{t("sameAsShipping")}</option>}
        {extraOption && <option value={extraOption.value}>{extraOption.label}</option>}
        {addresses.map((address) => (
          <option key={address.id} value={address.id}>
            {t(address.isDefault ? "savedAddressOptionDefault" : "savedAddressOption", {
              name: address.name,
              line1: address.line1,
              city: address.city,
            })}
          </option>
        ))}
        <option value="new">{t("newAddress")}</option>
      </select>
      <span id={`${id}-tip`} className="sr-only">
        {title}
      </span>
    </label>
  );
}

// Every field carries its localized tooltip twice over: `title` (hover) and an sr-only
// `aria-describedby` help text (screen readers / keyboard-only users) — i18n_1 tooltip coverage.
function Field({ name, label, type = "text", autoComplete, maxLength, defaultValue, required = false, title, onChange }: {
  name: string;
  label: string;
  type?: string;
  autoComplete?: string;
  maxLength?: number;
  defaultValue?: string;
  required?: boolean;
  title: string;
  onChange?: (value: string) => void;
}) {
  return (
    <div>
      <label htmlFor={name} className="block text-sm font-medium" title={title}>{label}</label>
      <input
        id={name}
        name={name}
        type={type}
        required={required}
        autoComplete={autoComplete}
        maxLength={maxLength}
        defaultValue={defaultValue}
        title={title}
        aria-describedby={`${name}-tip`}
        onChange={onChange ? (event) => onChange(event.currentTarget.value) : undefined}
        className="mt-1 w-full rounded-md border border-neutral-300 px-3 py-2 text-sm"
      />
      <span id={`${name}-tip`} className="sr-only">
        {title}
      </span>
    </div>
  );
}

function Row({ label, value, muted = false, testId }: { label: string; value: string; muted?: boolean; testId?: string }) {
  return (
    <div className={muted ? "flex justify-between text-neutral-500" : "flex justify-between"} data-testid={testId}>
      <span>{label}</span>
      <span>{value}</span>
    </div>
  );
}

function defaultAddress(addresses: AddressDto[], purpose: "Billing" | "Shipping") {
  return addresses.find((address) => address.isDefault && canUse(address, purpose))
    ?? addresses.find((address) => canUse(address, purpose));
}

function canUse(address: AddressDto, purpose: "Billing" | "Shipping") {
  return address.purpose === "Both" || address.purpose === purpose;
}

function CardIcon(): ReactNode {
  return (
    <svg viewBox="0 0 74 28" width="74" height="28" role="img" aria-hidden="true" className="h-7 w-auto">
      <rect x="1" y="4" width="72" height="20" rx="4" fill="#f8fafc" stroke="#cbd5e1" />
      <rect x="8" y="10" width="18" height="4" rx="1" fill="#94a3b8" />
      <rect x="8" y="17" width="32" height="3" rx="1.5" fill="#64748b" />
      <circle cx="55" cy="16" r="5" fill="#ef4444" opacity=".9" />
      <circle cx="61" cy="16" r="5" fill="#f59e0b" opacity=".85" />
    </svg>
  );
}

function StripeIcon(): ReactNode {
  return (
    <svg viewBox="0 0 74 28" width="74" height="28" role="img" aria-hidden="true" className="h-7 w-auto">
      <rect width="74" height="28" rx="5" fill="#635bff" />
      <text x="37" y="18" textAnchor="middle" fontFamily="Arial, Helvetica, sans-serif" fontSize="14" fontWeight="700" fill="white">stripe</text>
    </svg>
  );
}

function ApplePayIcon(): ReactNode {
  return (
    <svg viewBox="0 0 74 28" width="74" height="28" role="img" aria-hidden="true" className="h-7 w-auto">
      <rect width="74" height="28" rx="5" fill="#000" />
      <text x="37" y="18" textAnchor="middle" fontFamily="Arial, Helvetica, sans-serif" fontSize="13" fontWeight="700" fill="white"> Pay</text>
    </svg>
  );
}

function GooglePayIcon(): ReactNode {
  return (
    <svg viewBox="0 0 74 28" width="74" height="28" role="img" aria-hidden="true" className="h-7 w-auto">
      <rect width="74" height="28" rx="5" fill="#fff" stroke="#dadce0" />
      <text x="17" y="18" textAnchor="middle" fontFamily="Arial, Helvetica, sans-serif" fontSize="15" fontWeight="700" fill="#4285f4">G</text>
      <text x="43" y="18" textAnchor="middle" fontFamily="Arial, Helvetica, sans-serif" fontSize="13" fontWeight="700" fill="#202124">Pay</text>
    </svg>
  );
}

function PayPalIcon(): ReactNode {
  return (
    <svg viewBox="0 0 74 28" width="74" height="28" role="img" aria-hidden="true" className="h-7 w-auto">
      <rect width="74" height="28" rx="5" fill="#ffc439" />
      <text x="37" y="18" textAnchor="middle" fontFamily="Arial, Helvetica, sans-serif" fontSize="13" fontWeight="700" fill="#003087">PayPal</text>
    </svg>
  );
}
