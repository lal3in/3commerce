# 0080 — Shipping quotes are built from the cart on the server

Status: Accepted — implemented
Area: Checkout / Fulfillment / Catalog / money
Decided: audit 2026-12-03 remediation, work package A10 (the residual risk ADR-0071 left), decision default D4
Touches: [0028](./0028-product-supply-profiles-composable-supply.md) (offers name the supplier; shipping quotes; per-supplier origins), [0071](./0071-shipping-charged-from-a-recorded-quote.md) (recorded quotes, checkout's quote judgement), [0072](./0072-checkout-storefront-is-gateway-resolved-and-admitted.md) (storefront admission), [0078](./0078-stock-reserved-at-checkout.md) (the bus request/response pattern)

## Context

ADR-0071 made checkout charge shipping only from a quote Fulfillment recorded. The quote **request** was still the
client's: the storefront posted `POST /api/fulfillment/shipping/quote` with an origin and a parcel (a fixed Sydney
origin and a 500 g parcel), and even a `tenantId`. A crafted request with a 1 g parcel, or an origin next door to the
destination, got a cheaper real carrier rate, which was recorded and then honoured at checkout. Catalog had each
variant's item and package dimensions, but nothing outside Catalog knew them. Fulfillment's inventory locations carry no
address text; Ordering already projects each supplier's warehouse address (`SupplierWarehouseCopy`, from Entity's
`SupplierWarehouseChanged`).

## Decision

1. **Ordering quotes the cart: `POST /cart/shipping-quotes`.** It is anonymous and keyed by the cart cookie, like the
   rest of `/cart`. The body carries only the **destination** (plus an optional storefront hint and service). There is
   no origin or parcel field, and an extra one in the JSON is never read. The storefront is admitted by checkout's own
   rule (ADR-0072), the cart must be in its currency, and an unserved ship-to country is refused (6). The tenant is the
   gateway's, never the body's.
2. **The parcels and origins are built on the server, from the cart.**
   - Each line's offer is resolved exactly as checkout resolves it (approval-gated, this store and currency). Only
     lines that ship are quoted (the same `CartShipping.LineRequiresShipping` checkout uses). A cart where nothing ships
     answers no rates and `requiresShipping = false`.
   - **Origin:** the line's offer names its supplier; the line leaves from that supplier's warehouse
     (`SupplierWarehouseCopy`, tenant-filtered). This covers Warehouse and Dropship lines alike, because both are
     shipped from a supplier's warehouse address. A line with no offer, or whose supplier has no warehouse on record,
     ships from Fulfillment's **configured default origin** (`Shipping:DefaultOrigin:*`, default the old Sydney
     placeholder). Lines are grouped by origin.
   - **Shipping unit:** Catalog publishes each variant's shipping unit on `ProductUpserted` (appended
     `ShipWeightGrams`/`ShipLengthMm`/`ShipWidthMm`/`ShipHeightMm`): the package (boxed) dimension, else the item's, per
     field. Ordering projects it onto `ProductVariantCopy`. A single-SKU line uses its product's only variant. Unknown
     fields are packed as Fulfillment's default parcel (`Shipping:DefaultParcel:*`, mt4_11).
3. **Ordering asks Fulfillment over the bus:** `QuoteShipping` → `ShippingQuotesResult`, 10 s, the ADR-0071/0078
   request/response pattern. No answer is 503 `ShippingUnavailable` (19). Fulfillment's `CartShippingQuoteConsumer`
   packs each origin group, quotes it, and **records** every offered rate.
4. **The packing rule** (`ParcelPacking`) puts each origin group into ONE parcel:
   - weight = Σ unit weight × quantity;
   - each unit's sides are sorted longest-first, and the box takes the largest longest side, the largest middle side and
     the largest shortest side over all units (the smallest box any single unit fits in);
   - when the units' total volume does not fit that box, its height grows to `ceil(volume / (length × width))` (units
     stacked on the base).

   Deliberately simple: no bin-packing, no carrier box catalogue, no splitting into several parcels. Neither the
   weight nor a side can shrink below what the cart holds.
5. **Multi-origin carts are one quote per origin, summed.** Each origin group is quoted on its own. A service is
   offered only when **every** group can ship it in the same currency; its amount is the sum of the groups' amounts and
   its estimate is the slowest group's. A service missing from any origin is not offered. The recorded row holds the
   summed amount, so checkout's ADR-0071 judgement is unchanged.
6. **A quote is tied to the cart's contents.** The cart signature (`ShippingCartSignature`: SHA-256 over the merged,
   sorted product/variant/quantity lines; prices, titles and line order don't count) is recorded on every quote row
   (`fulfillment."ShippingQuotes".CartSignature`, plus `ParcelWeightGrams` for support) and returned by
   `ResolveShippingQuote` (appended). Checkout recomputes it from the cart it is checking out and refuses a quote for
   other contents, or one with no signature, with **400 `ShippingQuoteCartChanged` (30)**: "get shipping rates again".
   The storefront drops its rates whenever the cart's contents change on the checkout page.
7. **Fulfillment's client-parcel endpoints record nothing.** `POST /shipping/quote` still answers rates for a parcel the
   caller describes, as an estimate, but records nothing and every `quoteId` is null. `/shipping/quote/groups` and
   `/shipping/revalidate` never recorded. Chargeable quote ids come only from the cart endpoint.
8. **The client still chooses.** It picks among the returned rates (by `quoteId`) and supplies the destination. The
   cart preview (ADR-0051/0054) asks the same cart endpoint, so the rate it scores promotions against is the rate checkout
   offers.

Rejected:
- **The storefront keeps sending a parcel that Ordering signs.** The storefront would still choose the parcel.
- **Fulfillment fetches the cart from Ordering.** That is a synchronous read in the other direction, and Fulfillment
  would need offers and catalogue dimensions it does not own.
- **Locations as origins.** Fulfillment's `InventoryLocation` has no address text (only an Entity address id), and
  dropship lines hold no stock. The supplier warehouse address Ordering already projects is the one origin both kinds
  of line share. Origins can move to stock locations once locations carry addresses.

## Consequences

- A client can no longer influence what a shipping quote prices: the origin, the parcel and the tenant are the
  server's. It can only choose among the rates for its own destination.
- A cart changed after quoting must be quoted again. Checkout refuses the stale quote before anything is reserved or
  charged.
- Money tracing: the charged `ShippingMinor` still comes from the recorded row, so refunds (which read the order's
  `ShippingMinor`), renewals (no shipping) and tax on shipping are unchanged. A second storefront sharing the currency
  is unaffected, because a quote stays bound to the storefront it was asked for (ADR-0071), and offers resolve per
  storefront.
- **No backfill.** Variant copies projected before this change have no shipping unit, so they pack as the default
  parcel until the product is next saved in Catalog (which re-publishes `ProductUpserted`). That is a server-side
  default, never a client value. There is no deployed environment to backfill.
- **Real carriers and remote origins.** Origins now differ per supplier, so a supplier abroad is quoted cross-border.
  This is the intended charge. The Fake carrier still quotes in the requested currency.
- The cart preview now records quotes too (it did before, through the old endpoint). Rows are pruned a day after
  expiry, and the preview caches each quote for 5 minutes per cart contents and destination.
- Pinned by `ParcelPackingTests` and `ParcelResolverTests` (Fulfillment unit), `ShipmentPlanTests`,
  `ShippingChargeTests` and `OrderingProblemsTests` (Ordering unit), `ShippingQuoteCheckoutTests` (integration: a
  crafted origin and parcel are ignored, the parcel is built from the cart and leaves from the supplier warehouse, a
  multi-origin cart pays both quotes, a quote taken before the cart changed is refused), `ShippingQuoteEndpointTests`
  (the estimate endpoint records nothing), and the Playwright `promotion-shipping-parity` spec.
