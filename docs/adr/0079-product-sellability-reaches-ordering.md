# 0079 — Unsellable products can't be bought: product status and publication reach Ordering

Status: Accepted — implemented
Area: Catalog / Ordering / checkout / messaging / money
Decided: audit 2026-12-03 remediation, work package A9 (audit money F8, F9, F10; messaging F2; security F-B)
Touches: [0008](./0008-database-per-service-single-postgres.md) (local read copies, no cross-service queries), [0038](./0038-per-currency-shelf-prices-and-tax-entry.md) (a product missing a price in the currency is hidden), [0059](./0059-checkout-enforces-storefront-currency-and-catalog-offer-gate.md) (shown == sellable == charged), [0072](./0072-checkout-storefront-is-gateway-resolved-and-admitted.md) (which storefront a request is for)

## Context

Catalog's public endpoints show a product only when it is `Active` and, on a storefront, only when it is **published**
there. Ordering never learned either fact:

- `ProductUpserted` carried no status; Ordering's `ProductCopy` had none.
- `DELETE /admin/products/{id}` published nothing, and neither did publish or unpublish on a storefront.
- Offers have no FK to products, so a deleted product's offers stayed Active everywhere.
- `POST /cart/items` checked only that the product copy existed and had a price; checkout checked offers and prices.

So `POST /api/ordering/cart/items { productId }` with a known id bought an Inactive, unpublished or deleted product
(F8 / F-B / F2). Two money defects sat beside it: checkout priced a line with no price in the cart's currency from the
product's base price in **another** currency (`?? ProductCopies.Find(id).MinPriceMinor`, F9), and the storefront-wide
discount was computed with a `double` (F10).

## Options considered

1. **A `Status` field on `ProductUpserted`.** Rejected as the only carrier. `ProductUpserted` is a large message (all
   variants and prices), unversioned, and also sent by the importer: a backfill would have to re-send the whole catalogue,
   and an overtaken upsert would carry an old status. It also cannot express publication, which is per storefront.
2. **One snapshot event per product (status + the set of storefronts it is published on).** Rejected: two concurrent
   publication changes on different storefronts each compute a snapshot without the other's change, and the later one
   silently drops the earlier.
3. **Two small, versioned facts** (chosen): `ProductStatusChanged` per product and `ProductPublicationChanged` per
   (product, storefront), each with `AsOf`. Concurrent changes on different storefronts never collide, and a backfill
   is cheap.

## Decision

1. **Contracts (additive, `BuildingBlocks.Contracts.Catalog`).**
   - `ProductSaleStatus` — `Active = 1`, `Inactive = 2`, `Deleted = 3` (a number on the wire).
   - `ProductStatusChanged(TenantId, ProductId, Status, AsOf)`.
   - `ProductPublicationChanged(TenantId, ProductId, StorefrontId, Published, AsOf)`.
2. **Catalog publishes them in the same outbox transaction as the change.**
   - Status: on product create, on every save (`AsOf` = `UpdatedAt`) and on importer create.
   - Deleted: on delete (`AsOf` = now). The delete also **deactivates every offer of the product** and publishes each
     `OfferChanged` (Active = false).
   - Publication: on publish and unpublish (`AsOf` = the publication's `UpdatedAt`), and for each publication a storefront
     duplicate copies as Published.
3. **Ordering projects them into its own tables.**
   - The tables are `ProductStatusCopies` (key: product) and `ProductPublicationCopies` (key: product + storefront),
     separate from `ProductCopy`, so the events need not arrive in order.
   - A message applies only when its `AsOf` is not older than the held state. `Deleted` is terminal, because product ids
     are UUIDv7 and never reused.
4. **One sellability rule, fail closed** (`ProductSellability.Check`). A product sells on a storefront only when its
   status is `Active` and it is published there. An unknown status or a missing publication counts as not sellable.
   - **Add to cart** refuses with 404 problem+json: `cartRefusal` 6 `ProductInactive`, 7 `ProductNotPublished` or 8
     `ProductDeleted`.
     - The storefront is the gateway's header, else an optional `storefrontId` hint in the body (ADR-0072 precedence).
     - With no store context, only the status is checked.
     - The storefront's `addToCart` now names its store.
   - **Checkout** checks every cart line against the admitted storefront before anything is priced, reserved or charged.
     It answers **400 `ProductUnavailable` (28)** with `unavailableLines[] { productId, variantId, title, reason }`.
     - Reasons: 1 Inactive, 2 Deleted, 3 NotPublished, 4 UnknownVariant (the line's variant is gone).
   - **`GET /cart/summary`** reports the same block and `unavailableLines`, and the cart page marks each line.
5. **No price in the cart's currency is refused (F9).** A line's catalogue price is its variant's price in **its**
   currency. For a single-SKU product only, it is the base price when that is already in the line's currency.
   - A line with neither that nor an effective offer price gets **400 `NotPricedInCurrency` (29)** with `unpricedLines`.
   - The summary reports it as reason 5.
6. **The storefront discount is integer arithmetic (F10).** `StorefrontDiscount.MinorFor` = `(subtotal × bps + 5000) / 10000`,
   which is half away from zero like the old `Math.Round(…/10000.0)`. Checkout, the cart summary and `PricingEngine`
   all use it.
7. **Backfill: re-publish, never default.** Copies that predate these facts have no status and no publication, so they
   are not sellable until Catalog re-states them.
   - `POST /api/catalog/admin/products/republish-facts?tenantId=` (admin, audited) re-publishes:
     - the status of every product of the tenant;
     - the state of every publication of a product that still exists.
   - It is idempotent (`AsOf` = each entity's `UpdatedAt`) and **asynchronous**: it answers 202 at once and publishes
     the `RepublishProductFacts(TenantId, cursor…)` command; Catalog's `RepublishProductFactsConsumer` handles one batch
     of 500 and sends itself the next, each batch with its own outbox transaction, so a crash resumes at the last
     committed batch. A first, synchronous version timed out at the gateway (30 s) on a 10 400-product dev catalogue
     after 7 500 products and no publications.
   - `dev-up.sh --seed` and the demo seed call it.
   - Defaulting existing copies to Active was rejected: it would leave every hidden product sellable until its next edit,
     which is the defect itself. A deleted product needs no backfill: Catalog has no row for it, so nothing re-publishes
     its publications, and Ordering never sells it again.

## Consequences

- Shown == sellable == charged now covers product status and publication, not only supply and currency (ADR-0059).
- **Release step:** after deploying, call the republish once per tenant. Until then, checkout refuses products whose
  facts have not reached Ordering. No deployed environment exists today; dev re-runs it on every `--seed`.
- Tests that seed Ordering's copies directly must also seed the facts. The integration fixture's
  `MarkSellableEverywhereAsync` and its Catalog stand-in do this. `ProductSellabilityCheckoutTests` exercises the real
  events.
- Not changed: subscription **renewals** of a product that is later deactivated or deleted still renew (Payments owns
  renewals; that is a product decision, not this defect).
- Pinned by `ProductSellabilityTests` (unit: the rule, the `AsOf` guard, terminal delete, the F9 price lookup and
  integer-discount parity with the old rounding over 375 000 cases), `OrderingProblemsTests` (wire values) and
  `ProductSellabilityCheckoutTests` (integration through Catalog's API and the bus: inactive, unpublished, never
  published, deleted with offers deactivated, unpriced, republish).
