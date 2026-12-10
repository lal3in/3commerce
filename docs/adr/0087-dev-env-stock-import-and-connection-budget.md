# 0087 — A long-lived dev stack stays usable: E2E stock is topped up, the catalog import is incremental and fails loudly, every service caps its connection pool

Status: Accepted — implemented
Area: dev tooling / Catalog / Gateway / deploy / E2E
Decided: audit 2026-12-03 remediation, work package C6 (ops 18, 19), pulled forward to unblock the phase-B release
Touches: [0004](./0004-neutral-catalog-schema-supplier-importer.md) (sample importer), [0009](./0009-local-dev-bare-dotnet-run.md) (bare-run dev), [0032](./0032-pgbouncer-connection-pooling.md) (PgBouncer overlay), [0078](./0078-stock-reserved-at-checkout.md) (checkout holds stock)

## Context

Three ways a long-lived dev database broke `dev-up` and the live suite (re-verified on develop 690fe75b, against the
owner's dev DB):

- **The E2E products ran out of stock.** Since ADR-0078 every checkout holds the warehouse stock it buys and a paid order
  consumes it. The demo seed set the on-hand of each scenario product's `variants.0` only. The catalog editor lists
  variants by id, but a cart line without a variant buys the *cheapest* one (Ordering `SelectVariant`). For
  `physical-multi-variant-tiered`, `variants.0` was variant C (49.99) while every checkout bought variant A (39.99). A
  stayed on its first-run 25 units until seed and Playwright checkouts drained it. Then the seed's store orders and six
  Playwright specs (admin RMA/refund, the RabbitMQ and observability portal checks) failed with 409 OutOfStock. The seed
  also created a new "Demo warehouse" location on every run (five on the owner's DB).
- **The catalog import timed out (ops 18).** `POST /api/catalog/admin/import-runs` runs the 10.5k-row sample import
  inside the request. The gateway gives every request 30 s (cluster `ActivityTimeout`). A re-import rewrote and
  re-published `ProductUpserted` for every product, and took 7–24 s when it finished. Often it didn't: the gateway
  answered 504 and the aborted request cancelled the import. 49 of the owner's 80 import runs never completed. On
  failure `dev-up.sh` retried three times with no pause, then printed "Up." anyway. The demo seed failed outright on the
  first 504.
- **Pools could outgrow the server (ops 19).** No connection string set `Maximum Pool Size`, so each of the 14 service
  databases could open Npgsql's default of 100 connections against `max_connections=300`. A heavy Playwright run hit
  `53300 too many connections`.

## Decision

1. **The seed tops E2E stock up on every run.** `dev-dummy-data.sh` calls `ensure_stock` for *every* variant of every
   scenario product. It sets on-hand to target plus what paid orders still hold at that item, so target units stay
   sellable. It reuses the first active "Demo warehouse" instead of creating a new one. All of this goes through the
   Fulfillment inventory API (the single stock owner), never SQL.
2. **Specs don't depend on leftover stock.** `e2e-support/stock.ts` `ensureSellableStock` tops a line up to at least 50
   sellable units at an active location, through the same API. It runs:
   - after the cart add in the order-creating helpers (`seedPaidOrder`, `driveCheckout`), for the variant the cart chose;
   - in a Playwright `globalSetup`, for every variant of the seeded warehouse scenario products bought through the UI.

   Only items Fulfillment already tracks are topped up, so a dropship or digital line is never given stock.
3. **The sample import is incremental.** A stored product that already matches its row is not written and not re-announced
   (`SampleDataImporter.ApplyRow` reports a change), so a re-import of the unchanged sample is a read-only pass. Its
   categories are the importer's own 12, ordered by id and created if missing. Before, the pick indexed an unordered read
   of every category, so a re-import could move products between categories.
4. **The import has its own gateway route.** The route `catalog-import` matches only `POST /api/catalog/admin/import-runs`
   and sends it to the `catalog-import` cluster. That cluster has the same destination as `catalog` but a 5-minute
   `ActivityTimeout`. Every other request keeps 30 s, and `GatewayConfigTests` pins both rules. Making the import an
   asynchronous job was rejected for now: it would change the endpoint's contract for a dev-only pain, and the importer
   is meant to go behind the bus when real supplier feeds arrive.
5. **A failed import fails the bring-up loudly.** `dev-up.sh --seed` retries with a back-off (10 s, then 20 s). If the
   import still hasn't landed, it prints `!! catalog import FAILED` and exits 5 after the readiness report. The demo seed
   (`catalog_import`) retries the same way, then fails as a required step (exit 1).
6. **Connection budget.** Every service connection string sets `Maximum Pool Size=16`:
   - bare-run `appsettings.json`;
   - `appsettings.Container.json`, which compose and the Helm app pods read;
   - the PgBouncer overlay;
   - the Helm migrator helper.

   The arithmetic, with one replica per service:

   | | Connections |
   |---|---|
   | 14 service databases × 16 | 224 |
   | `max_connections` | 300 |
   | Headroom | 76 |

   The headroom covers GlitchTip (two at idle), pgAdmin, migrations, psql and the 3 superuser-reserved slots. A pool at
   its cap makes a burst wait briefly for a free connection (Npgsql's 15 s `Timeout`); it no longer fails with `53300`.
   `ConnectionPoolBudgetTests` (unit lane) fails the build if a service connection string loses its cap, or if the caps
   add up to more than `max_connections` minus 60. Scaling a service to more replicas multiplies its share: re-check the
   sum, or put PgBouncer (ADR-0032) in front.

## Consequences

- `dev-up --dummy-data` and the live suite keep working on a dev DB reused for weeks. A release run no longer goes red on
  drained stock.
- A dev-up re-import no longer floods the bus with 10k `ProductUpserted` messages. The flip side: a read model that lost
  its product copies is not repaired by a re-import any more. `POST /api/catalog/admin/products/republish-facts` covers
  the ADR-0079 facts; repairing `ProductUpserted` copies would need a dedicated republish.
- The specs' top-ups use the same admin stock endpoint as an operator's stock count. A product a spec buys may show
  more on-hand than the seed set.
