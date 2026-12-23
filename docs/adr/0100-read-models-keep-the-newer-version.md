# 0100 — Read models keep the newer version: old events can't overwrite newer data

Status: Accepted — implemented
Area: messaging / read models (Ordering, Catalog, Payments) / Catalog, Entity and Fulfillment publishers
Decided: audit 2026-12-03 remediation, work package E7 (audit messaging F6)
Touches: [0008](./0008-database-per-service-single-postgres.md) (local read copies), [0043](./0043-storefront-scoped-carriers-payments-and-go-live-gate.md) (go-live readiness; its 2026-10-16 amendment added the readiness `AsOf`), [0079](./0079-product-sellability-reaches-ordering.md) (versioned sellability facts, `republish-facts`), [0083](./0083-storefront-visibility-enforced.md) (the storefront config `AsOf`)

## Context

`MassTransitExtensions.OutboxDeliveryIsolation` documents it: the bus-outbox delivery service sends up to six batches at
once, so **queue order is not publish order**. A consumer's retry (1–5 s after a `40001` or a transient error) can also
land a first delivery after a second one. Only some projections guarded against that: Catalog's readiness consumers
(`AsOf`), and since A9/B4 Ordering's product status/publication copies and its storefront config copy. Re-verified on
develop `dbad6567`, these "current truth" projections still applied whatever arrived last:

| Event (publisher) | Projection(s) | What a stale message did |
|---|---|---|
| `OfferChanged` (Catalog) | Ordering `OfferCopy` | re-activated a withdrawn offer and charged its price again |
| `ProductUpserted` (Catalog) | Ordering `ProductCopy` + variants + prices | restored old prices, variants and ship rules |
| `PromotionChanged` (Catalog) | Ordering `PromotionCopy` | revived a deactivated promotion or an old discount |
| `ProductTypeShippingPolicyChanged` (Catalog) | Ordering `ProductTypeShippingPolicyCopy` | decided which lines ship from an old policy (not in the audit list; same defect) |
| `StorefrontConfigChanged` (Catalog) | Payments `StorefrontLedgerAccounts` | a renewal charged an old tax rate (Ordering's copy was already guarded, ADR-0083) |
| `SupplierApprovalChanged` (Entity) | Ordering + Catalog `SupplierApprovalCopy` | showed and sold a suspended supplier's offers (`UpdatedAt = SentTime` was stored, never compared) |
| `SupplierWarehouseChanged` (Entity) | Ordering `SupplierWarehouseCopy` | stamped an old collection address on orders |
| `CurrencyChanged` (Entity) | Catalog `SupportedCurrency` | re-enabled a retired currency |
| `InventoryAvailabilityChanged` (Fulfillment) | Catalog `Variant.StockQuantity` | stepped the stock mirror back to an old figure (the contract had no version at all) |

## Decision

1. **Every such event carries the publisher's version** (additive, optional, `null` default):
   - `AsOf` (`DateTimeOffset?`) on `OfferChanged`, `ProductUpserted`, `PromotionChanged`, `ProductTypeShippingPolicyChanged`,
     `SupplierApprovalChanged`, `SupplierWarehouseChanged` and `CurrencyChanged` (`StorefrontConfigChanged` has had one since
     ADR-0083). It is the entity's own `UpdatedAt` — the offer's, the promotion's, the product's, the policy's, the supplier
     onboarding record's, the registry entry's — and, for a warehouse address (each change adds a row), the new address's
     `CreatedAt`. Every publisher already set that field in the same unit of work it publishes from.
   - `Version` (`long?`) on `InventoryAvailabilityChanged`: availability is an aggregate over several stock rows, with no
     single row whose `UpdatedAt` could order it. Fulfillment keeps a per-(tenant, product, variant) counter,
     `fulfillment."AvailabilityVersions"`, and `AvailabilityNotifier` increments it with one
     `INSERT … ON CONFLICT DO UPDATE … RETURNING` **before** it reads the quantity, in the same transaction as the read and
     the outbox row (its own READ COMMITTED transaction, or the caller's). The row lock makes a racing notifier of the same
     key wait until this one commits; it then reads a quantity at least as new under a higher version. Keys are locked in a
     fixed order (no deadlocks). The value is a hybrid clock, `GREATEST(held + 1, database clock in µs since the epoch)`, so
     it also never goes back after Fulfillment's database is restored from a backup.
2. **One rule, applied by every versioned projection** (`BuildingBlocks.Infrastructure.Messaging.ProjectionVersion`):
   - nothing held yet (a new row, or one written before versions existed): apply;
   - both versioned: apply when incoming **≥** held. A tie is a redelivery or a republish of the same state; it rewrites the
     same values, so a republish can also repair a copy.
   - **a message without a version** (a publisher older than the field, e.g. during a rolling deploy): it applies only while
     the copy holds no version either. Once a versioned message has applied, an unversioned one counts as the oldest
     possible and is dropped. The stored version after an apply is `incoming ?? held`, so an unversioned apply never clears
     a held version.
   - Times are compared as Postgres stores them: UTC, truncated to whole microseconds (`ProjectionVersion.Normalize`). A
     Linux clock fills 100 ns ticks, and without the truncation a redelivered message would compare newer than its own copy.
   This **tightens** ADR-0083 and the readiness consumers (the ADR-0043 amendment), which let an undated message
   apply over a dated copy: Ordering's `StorefrontConfigConsumer.IsStale` and the readiness `INSERT … ON CONFLICT … WHERE`
   (`r."AsOf" IS NULL OR r."AsOf" <= EXCLUDED."AsOf"`) now follow the same rule. Every current publisher stamps the field, so
   the only messages it drops are an old pod's during a deploy — the edit it carried is restated by the next edit or
   republish, where letting it through could have re-opened a store an operator had just closed.
3. **Consumers store the version and compare before they write.** New nullable columns: Ordering `AsOf` on `OfferCopies`,
   `ProductCopies`, `PromotionCopies`, `ProductTypeShippingPolicyCopies`, `SupplierApprovalCopies`, `SupplierWarehouseCopies`;
   Catalog `AsOf` on `SupportedCurrencies` and `SupplierApprovalCopies`, `StockVersion` on `Variants`; Payments `ConfigAsOf`
   on `StorefrontLedgerAccounts` (migrations `ReadModelVersions`). The read–compare–write runs in the consumer outbox's
   REPEATABLE READ transaction: a concurrent message that committed a change to the same row first makes this one's UPDATE
   fail with `40001`, and the retry re-reads and compares again; two first inserts fail one on the key (`23505`) and the
   retry finds the row. A stale `ProductUpserted` is dropped whole — variants, prices and ship rules included.
4. **Republish paths stamp the entity's own time.** `POST /admin/products/republish-facts` (ADR-0079) already sends each
   product's and publication's `UpdatedAt`, and the storefront configs with the store's `UpdatedAt`; Entity's
   `CurrencySeeder`, which republishes every default currency on each boot, now sends each registry row's `UpdatedAt`. A
   republish therefore ties with a copy that is current and never overwrites a newer edit still in flight.

## Consequences

- An operator's last edit wins in every read model, whatever order the broker delivers it in: a withdrawn offer, a
  suspended supplier, a disabled currency or promotion stays that way; an old tax rate is never charged again.
- Existing rows have no version, so the first versioned message after the deploy applies whatever it is — the state is no
  worse than before, and every later message is ordered.
- A test (or an operator tool) that hand-publishes one of these events over a copy a real publisher also feeds must carry an
  `AsOf` (or `Version`) newer than the publisher's; an undated override is now dropped (engineering-gotchas).
- `AsOf` orders by the time the publisher computed `UpdatedAt`, not its commit time. Two concurrent writes of the SAME entity
  at the publisher could commit in the opposite order of their timestamps; that is a lost update at the publisher itself
  (no concurrency token on those rows) and out of scope here.
- Out of scope: the Catalog stock mirror is still edited by the product editor and the availability event still goes out
  in a second transaction (audit messaging F7, work package E8). E8 can stage the notifier inside the stock transaction
  as it is: it already joins a caller's transaction.

## Tests

`ReadModelVersioningTests` (integration, real broker + consumer outbox + Postgres; each case delivers v1/v2 in both orders
and waits for the consumer's inbox row, so a dropped message is known to be processed): offer, product upsert, promotion,
supplier approval (Ordering and Catalog), warehouse, shipping policy, storefront config (Ordering and Payments), currency;
the undated rule on an offer; and the audit scenario end to end — a deactivated offer whose earlier activation is delivered
again afterwards stays inactive, and checkout keeps charging the catalogue price. `InventoryAvailabilityProjectionTests`
(the version rule on the stock mirror) and `InventoryServiceTests` (nine racing stock changes publish distinct versions and
the highest carries the final quantity). Unit lane: `ProjectionVersionTests` and Ordering `StorefrontVisibilityProjectionTests`.
