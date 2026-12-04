import Link from "next/link";
import { getTranslations } from "next-intl/server";
import { CheckoutBlock, getCart, getCartSummary, ProductUnavailableReason, PromotionBasis } from "@/lib/gateway";
import { resolveStorefront } from "@/lib/storefront-context";
import { resolveShippingBasis } from "@/lib/shipping-basis";
import { formatMoney } from "@/lib/money";
import { CartItemRow } from "@/components/cart/CartItemRow";

export const metadata = { title: "Cart" };

// 1000 bp → "10", 825 bp → "8.25" (the catalog string supplies the % sign and word order).
function formatRate(basisPoints: number): string {
  return (basisPoints / 100).toFixed(basisPoints % 100 === 0 ? 0 : 2);
}

// Dynamic (cookie-keyed cart), never cached.
export default async function CartPage() {
  const t = await getTranslations("cart");
  const cart = await getCart();
  // Storefront-wide discount (bps; 0 = none) — deducted from the items' subtotal only, shown as its own
  // line so what the cart shows matches what checkout charges. Null storefront (no context) → no discount.
  const storefront = await resolveStorefront();
  const discountBps = storefront?.discountBps ?? 0;
  // Threshold promotions (ADR-0051) are decided by Ordering, never here: /cart/summary runs the same
  // evaluator checkout runs, so shown == charged. When it is unavailable (null) the page falls back to
  // today's local storefront-discount math and simply shows no promotion rows.
  //
  // A free-shipping promotion is worth exactly the shipping amount, so the winner can depend on it. The
  // preview therefore ships Ordering the REAL carrier rate whenever a destination is known (a saved
  // default address, or the one already entered at checkout — a guest counts), quoted from the same
  // Fulfillment endpoint checkout's selected rate comes from. With no destination at all, Ordering
  // answers PROVISIONAL and the rows below say "may apply" instead of asserting a reward.
  const shippingBasis = await resolveShippingBasis(cart, storefront?.id ?? null);
  const summary = await getCartSummary(storefront?.id, undefined, shippingBasis);
  // GET /cart carries the ADD-TIME catalog price; the summary carries the OFFER-RESOLVED price actually
  // charged (ADR-0047). Every row below must sit on the SAME basis, or the subtotal, the deductions and
  // the items total visibly fail to add up when an offer overrides a line's catalog price.
  const subtotalMinor = summary?.subtotalMinor ?? cart.subtotalMinor;
  const storefrontDiscountMinor = summary
    ? summary.storefrontDiscountMinor
    : discountBps > 0
      ? // Ordering's integer rule (StorefrontDiscount.MinorFor, ADR-0079): half away from zero on integer minor units.
        Math.min(Math.floor((subtotalMinor * discountBps + 5000) / 10000), subtotalMinor)
      : 0;
  const promotions = summary?.appliedPromotions ?? [];
  const freeShippingApplied = summary?.freeShippingApplied ?? false;
  // Provisional: a shippable cart with no address yet, where free shipping and a cash discount are in
  // genuine contention. The figures above are the guaranteed floor — never more than the shopper is
  // charged — and free shipping is shown as possible, not decided.
  const provisional = summary?.basis === PromotionBasis.Provisional;
  const discountedSubtotalMinor = summary
    ? summary.itemsTotalMinor
    : subtotalMinor - storefrontDiscountMinor;
  const anyDeduction = storefrontDiscountMinor > 0 || promotions.length > 0;
  // What the shopper pays from the NEXT period on (ADR-0057). Shown whenever it differs from what they
  // are paying now, so a first-period-only deal cannot be mistaken for the ongoing price — the whole
  // point of "shown == charged" applied to the second invoice rather than only the first.
  const renewals = summary?.renewals ?? [];
  // Checkout would refuse this cart on THIS storefront (ADR-0059): say so before the shopper tries to pay,
  // with checkout's own rule. The cart cookie is shared by every store on the host, so a cart filled on
  // one store can be opened on another that sells in a different currency.
  const checkoutBlock = summary?.checkoutBlock ?? CheckoutBlock.None;
  // The lines checkout would refuse (ADR-0079) — a product no longer for sale here, or unpriced in the cart's
  // currency — keyed product:variant so each row can say why.
  const unavailableKey = {
    [ProductUnavailableReason.Inactive]: "unavailable.inactive",
    [ProductUnavailableReason.Deleted]: "unavailable.deleted",
    [ProductUnavailableReason.NotPublished]: "unavailable.notPublished",
    [ProductUnavailableReason.UnknownVariant]: "unavailable.unknownVariant",
    [ProductUnavailableReason.NotPricedInCurrency]: "unavailable.notPriced",
  } as const;
  const unavailableByLine = new Map<string, string>(
    (summary?.unavailableLines ?? [])
      .filter((line) => line.reason in unavailableKey)
      .map((line) => [
        `${line.productId}:${line.variantId ?? "default"}`,
        t(unavailableKey[line.reason as keyof typeof unavailableKey]),
      ]),
  );

  if (cart.items.length === 0) {
    return (
      <div className="text-center py-16">
        <h1 className="text-xl font-semibold">{t("emptyTitle")}</h1>
        <Link href="/search" title={t("tips.browseProducts")} className="mt-4 inline-block underline">
          {t("browseProducts")}
        </Link>
      </div>
    );
  }

  return (
    <div className="max-w-2xl mx-auto space-y-6">
      <h1 className="text-xl font-semibold">{t("title")}</h1>
      {checkoutBlock !== CheckoutBlock.None && (
        <p
          role="alert"
          data-testid="checkout-blocked"
          className="rounded-md border border-amber-300 bg-amber-50 px-4 py-3 text-sm text-amber-900"
        >
          {checkoutBlock === CheckoutBlock.CurrencyMismatch
            ? t("blockedCurrency", {
                cartCurrency: cart.currency,
                storeCurrency: summary?.storefrontCurrency ?? "",
              })
            : checkoutBlock === CheckoutBlock.ProductUnavailable || checkoutBlock === CheckoutBlock.NotPricedInCurrency
              ? t("blockedUnavailable")
              : t("blockedSupply")}
        </p>
      )}
      <ul className="divide-y divide-neutral-200">
        {cart.items.map((item) => (
          <CartItemRow
            key={`${item.productId}:${item.variantId ?? "default"}`}
            item={item}
            unavailableNote={unavailableByLine.get(`${item.productId}:${item.variantId ?? "default"}`)}
          />
        ))}
      </ul>
      <div className="space-y-2 border-t border-neutral-200 pt-4">
        <div className="flex justify-between">
          <span className="font-medium">{t("subtotal")}</span>
          <span className="font-semibold">{formatMoney(subtotalMinor, cart.currency)}</span>
        </div>
        {storefrontDiscountMinor > 0 && (
          <div className="flex justify-between text-emerald-700">
            <span>{t("discount", { percent: formatRate(discountBps) })}</span>
            <span>−{formatMoney(storefrontDiscountMinor, cart.currency)}</span>
          </div>
        )}
        {promotions.map((promotion) => (
          <div key={promotion.promotionId} className="flex justify-between text-emerald-700">
            <span>{t("promotion", { name: promotion.name })}</span>
            <span>−{formatMoney(promotion.discountMinor, cart.currency)}</span>
          </div>
        ))}
        {freeShippingApplied && (
          <div className="flex justify-between text-emerald-700">
            <span>{t("freeShipping")}</span>
            <span>−</span>
          </div>
        )}
        {provisional && (
          <div className="flex justify-between text-neutral-600" data-testid="free-shipping-provisional">
            <span>{t("freeShippingMaybe")}</span>
            <span>?</span>
          </div>
        )}
        {anyDeduction && (
          <div className="flex justify-between border-t border-neutral-100 pt-2">
            <span className="font-medium">{t("itemsTotal")}</span>
            <span className="font-semibold">{formatMoney(discountedSubtotalMinor, cart.currency)}</span>
          </div>
        )}
        {renewals.map((renewal) => (
          <div
            key={renewal.billingPeriod}
            className="flex justify-between text-neutral-600"
            data-testid={`renewal-${renewal.billingPeriod}`}
          >
            <span>{t(renewal.billingPeriod === 3 ? "renewsYearly" : "renewsMonthly")}</span>
            {/* Exclusive store (owner decision 2026-10-15): the renewal is charged this amount PLUS the rate in force
                at the renewal, as checkout adds tax to the first period — so it says "+ tax", never a bare figure. */}
            <span>
              {renewal.taxAdded
                ? t("renewalPlusTax", { amount: formatMoney(renewal.amountMinor, cart.currency) })
                : formatMoney(renewal.amountMinor, cart.currency)}
            </span>
          </div>
        ))}
      </div>
      {provisional && <p className="text-sm text-neutral-500">{t("provisionalNote")}</p>}
      <p className="text-sm text-neutral-500">{t("taxNote")}</p>
      <Link
        href="/checkout"
        title={t("tips.checkout")}
        className="block text-center rounded-md bg-neutral-900 text-white py-3 text-sm font-medium"
      >
        {t("checkout")}
      </Link>
    </div>
  );
}
