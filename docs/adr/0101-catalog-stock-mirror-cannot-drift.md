# 0101 — Catalog's stock copy cannot drift: Fulfillment owns it, atomically, with a resync

Status: Accepted — implemented
Area: messaging / Fulfillment (stock owner) / Catalog (read-model mirror) / Admin product editor
Decided: audit 2026-12-03 remediation, work package E8 (audit messaging F7)
Touches: [0028](./0028-composable-supply-offers.md) (stock single owner), [0078](./0078-stock-reservation-at-checkout.md) (reservations), [0100](./0100-read-models-keep-the-newer-version.md) (availability versions), [0098](./0098-admin-changes-audited-in-own-save.md) (admin audit in the unit of work)

## Context

ADR-0028 says Catalog's `Variant.StockQuantity` is a read-model projection of Fulfillment's `InventoryAvailabilityChanged`,
"never edited directly". Re-verified on develop `ce329827` it was still reachable three ways:

1. **The product editor wrote it.** `VariantWriteDto.StockQuantity` was assigned on create and on every update, and the
   Admin editor round-trips the loaded figure, so saving a product from a stale form overwrote Fulfillment's number (the
   storefront's `InStock` is `StockQuantity > 0`).
2. **The event left in a second commit.** `InventoryService`/`ReservationService` saved the stock change, and
   `AvailabilityNotifier` then opened a second transaction to bump the version, read the committed rows and stage the
   outbox message. A crash between the two commits left the mirror stale until the SKU next moved.
3. **No resync.** Nothing could republish the figures after a lost event, a restore or a corruption.

## Decision

1. **The editor never writes stock.** `VariantWriteDto.StockQuantity` is now an optional, ignored, trailing property (older
   clients and scripts that still send `stockQuantity` keep binding; the endpoints log a warning and drop it). A new variant
   starts at 0 and Fulfillment's event drives it. The editor DTO still returns the mirror so the Admin editor shows it
   **read-only** (tooltip: change stock in Fulfillment inventory). `scripts/dev-dummy-data.sh` no longer sends it (its
   `ensure_stock` already uses Fulfillment's stock API), and the approval-gated Playwright spec puts its stock on hand
   through Fulfillment.
2. **A stock change and its availability event are one transaction.** `AvailabilityNotifier.BeginAtomicAsync` opens the
   unit of work (a no-op inside a caller's transaction, such as a consumer's outbox transaction or the expiry sweep, which
   already is one). Every stock mutator calls it before touching stock and commits after the notifier has written the
   version, read the figure and staged the outbox row: set stock, restock, reserve, release (incl. the tombstone),
   expire, allocate and confirm. A failure anywhere rolls back both the stock rows and the event.
3. **A resync path.** `POST /admin/inventory/republish-availability` (Fulfillment, tenant-bound like the rest of
   `/admin/inventory`) republishes `InventoryAvailabilityChanged` for every (product, variant) the tenant has stock rows for,
   each with a fresh version, in batches of 200 keys (one transaction each). It needs the `fulfillment.manage` permission
   (PDP-checked by the new `PermissionGate` in Fulfillment; the `ops` and `admin` roles hold it), and records
   `fulfillment.inventory.republish_availability` with the key count in the last batch's own save (ADR-0098). Because
   every key gets a higher version (ADR-0100), Catalog applies it over whatever it holds, including a corrupted copy.

## Consequences

- A product save can no longer change what is sellable; stock moves only through Fulfillment.
- Catalog's `SampleDataImporter` still seeds a random mirror figure for the sample catalog (it is seed data, replaced as soon
  as Fulfillment publishes for that SKU, or by the resync).
- Fulfillment now depends on Identity's PDP for this one endpoint (`Authz:IdentityBaseUrl`, as Support and Payments).
- Tests: `StockMirrorIntegrityTests` (atomic commit/rollback, resync restores a corrupted mirror, refused without the
  permission, audited), `CatalogAdminTests` (a stale form leaves the mirror unchanged), plus the A8, E7 and audit-coverage
  suites unchanged.
