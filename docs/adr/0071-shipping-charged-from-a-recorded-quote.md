# 0071 — Shipping is charged from a recorded Fulfillment quote

Status: Accepted — implemented (amended by [0080](./0080-shipping-quotes-from-server-built-parcels.md): quotes are requested through Ordering from server-built parcels)
Area: Checkout / Fulfillment / money
Decided: audit 2026-12-03 remediation, decision default D4 (work package A1, audit money F6 + F20)
Touches: [0028](./0028-product-supply-profiles-composable-supply.md) (shipping quotes, expiry/revalidation), [0038](./0038-per-currency-shelf-prices-and-tax-entry.md) (tax on shipping), [0046](./0046-currency-registry-and-variable-decimal-money.md) (currency exponents), [0051](./0051-threshold-promotions-and-combinability.md) / [0054](./0054-cart-preview-shipping-basis-and-promotion-parity.md) (the preview's shipping basis), [0059](./0059-checkout-enforces-storefront-currency-and-catalog-offer-gate.md) (checkout refusal codes)

## Context

Checkout charged shipping from the request: `request.SelectedShippingAmountMinor ?? 499`. It only checked that the amount
was not negative and that the client-sent expiry was in the future. The storefront posted the amount from a hidden form
field. So anyone could POST `selectedShippingAmountMinor = 0` with a far-future expiry and ship for free, which also
shrank the tax base on exclusive regimes (audit money F6).

The currency was also ignored (F20). Carriers quote in their own currency: the Fake and Australia Post quote AUD, DHL
quotes EUR, FedEx and UPS quote USD. The form showed `A$6.50`, but checkout added `650` in the cart's currency, so a JPY
order paid ¥650 and a KWD order paid 0.650 KD. The flat fallback was `499` minor units for every currency: 4.99 for
cents currencies, but ¥499 and 0.499 KD.

## Decision

1. **Fulfillment records every quote it hands out.** `POST /shipping/quote` saves each returned rate as a
   `fulfillment."ShippingQuotes"` row. The row holds the tenant, the storefront, the carrier and service, the amount,
   the currency, the destination country and postcode, and the expiry. Each rate in the response carries its `quoteId`.
   Rows are pruned one day after they expire, as a range delete on the `ExpiresAt` index.
2. **Checkout is sent the quote id, never an amount.** `CheckoutRequest.SelectedShippingQuoteId` is resolved
   synchronously over the bus: request `ResolveShippingQuote(QuoteId, TenantId)`, answered by Fulfillment's
   `ShippingQuoteResolutionConsumer` with `ShippingQuoteResolution`. Checkout already makes a bus request for
   `AuthorizePayment`, and AGENTS.md allows synchronous reads outside a saga step. Checkout then charges the
   **recorded** amount, and only when the quote fits the order (`ShippingCharge.JudgeQuote`):
   - It exists for this tenant and was asked for **this storefront**. A second storefront that shares the currency may
     use a different carrier.
   - It is for **this ship-to country and postcode**, because the destination is what was priced.
   - It is **unexpired**. The recorded expiry is used, not one the client sends.
   - It is in **the cart's currency**. Anything else is refused with `ShippingQuoteCurrencyMismatch` (18). Nothing
     converts between currencies, because no sanctioned FX source exists.
   - If Fulfillment does not answer within 10 s, checkout returns `ShippingUnavailable` (19, **503**). Nothing has been
     booked yet, so the client can retry.
3. **`selectedShippingAmountMinor` is obsolete.** Sent without a quote id, it is refused (`InvalidShippingSelection`,
   8). Sent alongside a quote id, it is ignored. `selectedShippingService` and `selectedShippingExpiresAt` are only
   informational.
4. **Quotes are asked for in the order's currency.** `QuoteRequest.currency` (and `RateRequest.Currency`) is honoured
   only by the keyless **Fake**, which has a price list rather than a tariff. Its list is in major units and is converted
   with each currency's own exponent: 6.50 is AUD 650, EUR 650, ¥7 or KD 6.500. Real carriers ignore it and answer in
   their own currency. The storefront offers only recorded rates in the cart's currency, so a carrier quoting in
   another currency is simply not offered.
5. **The flat fallback is per currency and exponent-aware.** When no rate is selected, checkout charges
   `ShippingCharge.FlatFallbackMinor(currency)`. The amounts are kept in **major units** and converted with ISO 4217
   exponents:
   - built-in: 4.99 AUD, CAD, EUR, GBP and USD (499); ¥500 JPY (500); KD 1.500 KWD (1500); ¥35.00 CNY (3500);
   - per-currency config `Shipping:FlatFallback:<ISO>` (major units) wins over the built-in amount, and the value `off`
     turns the fallback off for that currency, so it charges carrier quotes only;
   - the opt-in `Shipping:FlatFallback:Default` covers currencies with no entry of their own. **It is unset by
     default**, so an unlisted currency fails closed: a shippable cart with no selected rate gets `ShippingRateRequired`
     (20) instead of a guessed amount.

   `GET /cart/summary` appends `flatShippingMinor`, so the storefront can show the fallback it will be charged.
6. **Tax and promotions are unchanged.** The resolved `shippingMinor` feeds the same steps as before: the not-shippable
   and collect-at-warehouse zeroing, the ship-rule waiver, the free-shipping promotion, and `ITaxStrategy`. Shipping tax
   therefore keeps working on inclusive and exclusive regimes. Refunds and renewals read the order's recorded
   `ShippingMinor`; renewals charge no shipping.

## Consequences

- A client can no longer set the shipping charge. The worst it can do is pick a different recorded rate for the same
  destination.
- **Remaining risk (closed by [ADR-0080](./0080-shipping-quotes-from-server-built-parcels.md)):** the quote's origin
  and parcel came from the client, so a crafted request with a tiny parcel could get a cheaper real rate. Since
  ADR-0080, chargeable quotes come only from Ordering's `POST /cart/shipping-quotes`, which builds the parcels and the
  per-supplier origins from the cart on the server; each quote is tied to the cart's contents (`ShippingQuoteCartChanged`
  30), and Fulfillment's `POST /shipping/quote` no longer records anything.
- Checkout depends on Fulfillment being reachable when a rate is selected. Without a selected rate (the flat
  fallback) it does not.
- The Fake carrier is still the fallback when a storefront has no carrier configured (mt4_6). It now quotes in the
  store's currency, so a non-AUD store with no carrier shows Fake rates in its own currency rather than AUD rates.
  Whether the Fake should ever quote in Production is a separate question for launch.
- Every order-creating path either posts a recorded `quoteId` or relies on the fallback: seeds, e2e helpers, live
  flows and `dev-dummy-data.sh`. Integration fixtures record quotes with `Phase3Fixture.SeedShippingQuoteAsync`. The
  Phase-3 host opts into `Default = 4.99` for its fictional test currencies, and leaves `QXF` off so the fail-closed
  refusal stays pinned.
- Pinned by `ShippingChargeTests` and `CarrierAdapterTests` (e2e-verify A3zs), `OrderingProblemsTests` (codes 18–20),
  and `ShippingQuoteCheckoutTests` (A4kz).
