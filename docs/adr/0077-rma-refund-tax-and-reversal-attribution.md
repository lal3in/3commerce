# 0077 — RMA refunds give the tax back, and the ledger reverses what the refund's lines say

Status: Accepted — implemented
Area: Support / Payments / Ordering / money
Decided: audit 2026-12-03 remediation, work package A7 (audit money F11, F12 and F3)
Touches: [0014](./0014-stripe-only-v1-double-entry-ledger.md) (the single refund path), [0038](./0038-per-currency-shelf-prices-and-tax-entry.md) (final shelf prices, inclusive vs exclusive), [0055](./0055-discounted-refund-basis-and-storefront-scoped-tax.md) (the discounted refund basis), [0063](./0063-customer-tax-invoices-and-credit-notes.md) (P1 line tax facts, P5 refund line attribution, § 16 OSS reversals), [0076](./0076-payments-for-cancelled-orders-are-refunded.md) (refund ids, `revenue.refunds`)

## Context

Three faults sat between Support's RMA amounts and Payments' ledger reversal.

1. **F11 — an RMA on a tax-exclusive store did not give the tax back.** Support's order copy knew each line's listed
   price and discount, but not its tax. `OrderSnapshotLine.RefundableMinor` was `UnitPrice × qty − discount share`,
   which is the PRE-tax value on a US/CA store, where the sales tax is added on top. A full RMA of a USD order paid
   95179 (items 90148 + shipping 499 + tax 4532) refunded 90148, and the shopper lost 4507 of item tax. Ordering
   already published each line's `TaxMinor` on `OrderConfirmed` (ADR-0063 P5); Support dropped it.
2. **F12 — Payments ignored the refund's attribution.** `ExecuteRefundConsumer` pro-rated tax AND shipping over the whole
   payment for every refund, even an RMA that named its lines and said `ShippingMinor = 0`. An EUR inclusive order
   (line 2499 + shipping 499) refunded 2499 by RMA reversed 416 of shipping income and under-reversed product revenue,
   while the credit note built from the same lines (Invoicing, ADR-0063) credits the line and no shipping.
3. **F3 — partial refunds drifted.** Each partial refund rounded its tax and shipping share on its own, so 3 × 100 of a
   300 sale with 100 tax reversed 33 + 33 + 33: one minor unit stayed in the tax liability, and revenue was
   over-reversed by one. Only the OSS split had a "the last reversal takes the remainder" rule.

Tracing the numbers further found a fourth fault on the SALE side: on an inclusive store Ordering sent Payments the
shipping CHARGE (VAT included) as the shipping income, while `TaxMinor` also contained the shipping's VAT. The sale
booked that VAT twice (as tax and as shipping income) and short-booked product revenue by the same amount. A refund that
reverses a line's real revenue then drives the store's revenue negative.

## Decision

1. **Support keeps the order's tax facts.** `OrderSnapshot.TaxInclusive` (from `OrderConfirmed.TaxInclusive`) and
   `OrderSnapshotLine.TaxMinor` (from `OrderLineInfo.TaxMinor`; `null` when the line's `TaxCategory` is `NotRecorded`,
   i.e. unknown, never "zero tax"). Migration `RefundTaxAttribution` adds the columns; existing rows read `null`.
2. **A return gives back the tax the shopper paid** (`OrderSnapshotLine.Refund` → `LineRefund`). For q of a line's units:
   net = their listed value less their discount share; tax = their share of the line's tax. On an EXCLUSIVE store the
   value is net + tax; on an INCLUSIVE store (AU GST, EU VAT) it is net, unchanged, because the tax is inside the price.
   A line whose tax is unknown refunds its net value, exactly as before.
3. **The units that close a line take its remainder.** Shares are pro-rated over the line's units, but the request that
   takes the last units of a line gets the line's discount and tax minus what earlier non-denied requests claimed
   (`LineClaim`, from the recorded `RmaRequestLine`s). A line returned unit by unit gives back exactly its whole value.
4. **Every refund line states its tax.** `RefundLine` gains `long? TaxMinor = null` (appended, additive): the tax inside
   the line's `AmountMinor` in both regimes. `RmaRequestLine` records `TaxMinor` and `TaxInclusive`;
   `RmaRefundAttribution` carries the tax onto each share, scaled by the same factor as the amount when the order's
   refundable-gross cap shrank it (rounded half away from zero, never more than the share).
5. **Payments reverses what the refund says** (`ReversalSplit`, pure, used by `ExecuteRefundConsumer`):
   - **Attributed** (lines set, and Σ lines + shipping == amount, P5's identity): shipping income = the named shipping,
     tax = Σ the lines' `TaxMinor`. The ledger then posts exactly what the credit note credits. A named shipping amount's
     own tax is not on the request, so that part alone is pro-rated (nothing names shipping today).
   - **Lines without tax** (an RMA on a snapshot from before this ADR): the named shipping holds, the tax is pro-rated.
   - **Amount-only** (admin goodwill, the orphan refund of ADR-0076, a pre-P5 request), or an attribution that does not
     add up: tax and shipping pro-rated on the amount (banker's rounding), as before.
   - **Final**: the refund that completes the payment (`RefundedMinor + amount ≥ AmountMinor`) takes the tax and shipping
     still standing, read from the payment's earlier refund entries (`PaymentReversals`, referenced by refund id, like
     `OssTaxReversals`). A payment refunded in parts nets its tax and shipping accounts to exactly zero.
   - Every part is clamped to what is still standing and to the amount, so a reversal never takes back more tax or
     shipping than the sale booked, and the revenue part is never negative.
   The OSS allocation (ADR-0063 § 16) is unchanged: it receives this tax and the same `final` flag.
6. **A chargeback is a final reversal.** It reverses the remaining gross, so it takes exactly the tax and shipping its
   earlier refunds left (the same `ReversalSplit` with `final: true`), not a pro-rata slice.
7. **Shipping income is booked net of its tax.** `AuthorizePayment.ShippingMinor` (and so `Payment.ShippingMinor`) is
   the shipping INCOME: on an inclusive store Ordering now sends the shipping charge less its VAT
   (`tax.Shipping.TaxMinor`); on an exclusive store the charge is already net. The field's meaning is documented on the
   contract and the entity. The sale then credits revenue, shipping and tax each with their real amounts.

## Rejected

- **Payments keeps its own copy of the order lines' tax** (consume `OrderConfirmed`). A second order projection, a new
  table and a backfill, only to recompute a number Support already has when it builds the refund. The refund line
  carrying its tax also makes the credit note and the ledger agree by construction.
- **Pro-rate the tax per line from the line's rate.** It reproduces the rounding the order already settled; the recorded
  `TaxMinor` is the tax that was actually charged.
- **Leave the inclusive-shipping sale booking alone.** With line-exact reversals it turns into negative product revenue
  on every inclusive store with taxed shipping.

## Consequences

- A US/CA shopper gets the sales tax back with a return. The RMA, the storefront's "refundable" amounts and the admin RMA
  totals all include it on exclusive stores; inclusive stores show and refund the same numbers as before.
- For an RMA, the ledger reversal equals the credit note: tax = Σ line tax, shipping = the named shipping, net = the rest.
- A sale refunded in parts, or refunded in part and then charged back, leaves no minor unit on the tax or shipping
  accounts.
- **Renewals and usage charges:** unchanged in amount. Their refunds are amount-only (`ChargeReference`, no lines), so
  they are pro-rated as before, and the final one now takes the remainder of the charge's own booked tax.
- **A second storefront sharing the currency:** unaffected. Every number is per payment, and each refund posts to the
  payment's own store accounts.
- **Existing data.** Snapshots projected before this ADR have no tax facts (`TaxMinor = null`). Their RMAs refund the
  pre-tax value and Payments pro-rates, exactly as before. There is no deployed environment, so nothing is backfilled;
  an environment with real orders would re-send `OrderConfirmed` to Support for exclusive-store orders. The consumer
  does not fill tax facts on a replay today, so that backfill would also need a fill rule (like the owner fill of
  `support-order-owner`). Payments rows booked before point 7 keep shipping income gross of VAT; their final reversal
  clamps the shipping part so revenue is never negative.
- Pinned by `RmaRefundTaxTests` (Support unit), `RefundReversalSplitTests` (Payments unit, the real consumer and
  chargeback on the test harness), `RefundAttributionTests` (integration: exclusive full RMA, partial RMA, inclusive
  RMA, ledger = credit note) and `MoneyFlowTests.An_inclusive_store_books_shipping_income_net_of_its_vat`.
