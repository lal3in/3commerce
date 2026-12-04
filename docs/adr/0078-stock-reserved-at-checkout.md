# 0078 — Warehouse stock is held at checkout, before the card is charged

Status: Accepted — implemented
Area: Checkout / Fulfillment / messaging / money
Decided: audit 2026-12-03 remediation, work package A8 (audit money F15, messaging F15), decision default D3
Touches: [0028](./0028-product-supply-profiles-composable-supply.md) (Fulfillment is the single stock owner; reservations), [0071](./0071-shipping-charged-from-a-recorded-quote.md) (the synchronous bus-request pattern), [0073](./0073-durable-checkout-timeout.md) (the payment window, `OrderCancelled("checkout timed out")`), [0074](./0074-checkout-idempotency.md) (the attempt is recorded before `AuthorizePayment`)

## Context

Fulfillment had a reservation service (`ReserveAsync`/`ReleaseAsync`) that nothing called. Checkout never read stock. At
`OrderConfirmed`, `ReservationService.ConfirmAsync` took `min(onHand, remaining)` per location and silently dropped the
rest, and `InventoryItem.ConfirmReservation` floored on-hand at 0. An automatic Inventory hold existed
(`EvaluateInventoryHoldAsync`: available < demand → hold), but it ran per order after payment: two concurrent orders for
the last unit both saw `available = 1`, both confirmed, both were charged and shipped. Releasing any hold then fulfilled
the order with the same silent shortfall.

## Options considered

1. **Ordering-local availability read model + an asynchronous reservation on `CartSubmitted`.** Rejected. The
   projection lags, two checkouts both pass it, and ADR-0074 authorizes (a saved card is charged at once) right after
   `CartSubmitted` commits — the loser would be charged before the asynchronous reservation could refuse it, which is
   exactly the money problem D3 forbids.
2. **Gate on available stock without holding it.** Rejected: the race stays open between the check and the confirmation.
3. **A synchronous reservation request to Fulfillment before the attempt is recorded** (chosen). The same bus
   request/response checkout already uses for Payments and the shipping quote (ADR-0071), allowed by AGENTS.md
   (read-time synchronous calls outside a saga step). Fulfillment, the single stock owner, decides atomically.

## Decision

1. **Checkout holds warehouse stock last, before recording anything.** After every other gate and the coupon reservation,
   checkout sends `ReserveStock(orderId, tenantId, lines, expiresAt)` with the cart's **Warehouse** lines (by the
   resolved offer's `FulfilmentType`; dropship, digital, service and offerless lines hold no stock) and waits up to
   10 s for `StockReservationResult`. Fulfillment holds every line in full across active locations, or **nothing**.
   - Short → **409 `OutOfStock` (26)** with `shortages[] { productId, variantId, title, requested, available }`; the
     coupon hold is released; nothing is recorded or charged; the cart is unchanged.
   - No answer → **503 `StockUnavailable` (27)**; the coupon hold is released and `ReleaseStock` is published, because
     Fulfillment may still hold stock for that order id.
   - A commit that loses its cart race (ADR-0074) also publishes `ReleaseStock`.
   A single-SKU product's cart line carries the empty variant id (Ordering's synthetic default variant); stock is kept
   under a null variant, so both sides normalise it.
2. **One hold per order** — `fulfillment."StockReservations"` (`OrderId` unique, `Status` Active / Confirmed / Released /
   Expired as a concurrency token, `ExpiresAt`, `EndReason`). The quantities live in the movement ledger: an order holds,
   per inventory item, `OrderReserved − OrderCancelled − ReservationExpired − OrderConfirmed`, mirrored in
   `InventoryItem.QuantityReserved`. Every operation is idempotent per order. A release that finds no hold leaves a
   Released **tombstone**, so a `ReserveStock` that arrives later (it overtook the release) is refused.
3. **Concurrency.** Every writer runs in REPEATABLE READ (consumers via the EF outbox; the sweep and the hold-release
   HTTP path open one). Two holds racing for the same item both write its counters, so the second fails with 40001 and
   the retry re-reads — stock can never be held twice. To keep that retry off the hot path, the `stock-reservation`
   endpoint is **partitioned by tenant** in-process; replicas still race safely through the retry.
4. **Release** — `StockReservationReleaseConsumer` (queue `stock-reservation-release`) consumes `OrderCancelled` for every
   reason (payment window timed out, payment not authorized, admin cancel) and `ReleaseStock`. A confirmed hold is never
   released.
5. **Expiry** — a hold lasts the payment window (30 min) + 5 min grace (`CheckoutEndpoints.StockHoldGrace`); normally the
   saga's `OrderCancelled` releases it first. The `stock-reservation-expiry` job (mt6_3 scheduled-job pattern, every
   minute at :30, `Scheduling:Enabled`, Mission Control) takes `pg_try_advisory_xact_lock(hashtext('fulfillment.stock-reservation-expiry'))`
   and expires ≤ 200 lapsed Active holds per run (`ReservationExpired` movements). It exists for holds whose checkout
   was never recorded (a timeout, a crash between reserving and committing). A paid order's hold has no expiry.
6. **Confirmation consumes the hold; a shortfall holds the order.** On `OrderConfirmed`, Fulfillment first *allocates*:
   the order's hold is pinned (no expiry, re-opened if it had lapsed) and counted only up to what is still on hand at
   each item, and any gap is topped up from sellable stock. If stock still cannot cover a line, the order gets an
   **Inventory hold** and Fulfillment publishes **`OrderStockShortfall(orderId, tenantId, holdId, lines, occurredAt)`**
   (+ metric `fulfillment_stock_shortfall_total`, warning log) — it is never shipped short. Otherwise `ConfirmAsync`
   consumes exactly the ordered quantities and releases anything held beyond them. Releasing an Inventory hold re-runs
   the allocation: still short → held again, still captured. `InventoryItem.ConfirmReservation` now refuses to consume
   more than is reserved or on hand (it used to floor at 0).
7. **Catalog stays a projection.** Every reserve, release, expiry and confirmation publishes
   `InventoryAvailabilityChanged` with available = on hand − reserved, so the storefront shows held stock as gone.
8. **Metrics** (meter `3commerce.fulfillment`): `fulfillment_stock_reservations_total{outcome=reserved|insufficient}`,
   `fulfillment_stock_reservations_ended_total{reason=released|expired}`, `fulfillment_stock_shortfall_total` — for
   audit WP C3's alerts.

## Consequences

- Two shoppers can no longer both pay for the last unit: the second is refused 409 before anything is recorded or charged.
- Checkout now depends on Fulfillment for any cart with a Warehouse line (as it already did for a selected shipping
  quote). A Fulfillment outage refuses those carts with 503; carts without Warehouse lines are unaffected.
- An abandoned checkout keeps its units unsellable for up to the payment window (30 min) plus the sweep's minute;
  the 5-minute grace only applies to holds whose checkout was never recorded.
- A stock count that sets on-hand below the holds (allowed — it is the physical truth) turns into Inventory holds and
  `OrderStockShortfall` events for the affected paid orders, not into silent short shipments.
- A warehouse offer with no inventory row is out of stock (it used to sell and be held after payment). Seeds must stock
  warehouse products: `dev-dummy-data.sh` holds 500 of each physical warehouse scenario, and the `out-of-stock-hold`
  scenario now checks out its one unit and loses it before payment, so the demo still shows a held order.
- Rollout: orders paid before this change have no hold; their confirmation allocates from sellable stock (same rule).
  Fulfillment gains `StockReservations`, `JobRuns` and `ScheduleOverrides` tables (migration `StockReservations`).
- Pinned by `InventoryReservationTests` + `OrderingProblemsTests` (unit) and `StockReservationTests`,
  `ReservationServiceTests`, `OrderHoldTests` (integration).
