# 0073 — The checkout timeout is a deadline on the saga row, fired by a replica-safe sweep

Status: Accepted — implemented
Area: Checkout / messaging / scheduling
Decided: audit 2026-12-03 remediation, work package A3 (audit messaging F1)
Touches: [0007](./0007-checkout-saga.md) (the checkout saga), [0052](./0052-coupon-codes.md) (coupon hold released on OrderCancelled), [0061](./0061-bus-startup.md) (bus startup)

## Context

The checkout saga (`CheckoutStateMachine`) cancels a checkout that is not paid within 30 minutes. It did that with a
MassTransit `Schedule` on `cfg.UseInMemoryScheduler()` in Ordering's `Program.cs`. The scheduled `CheckoutExpired`
message lived only in that process's memory:

- An Ordering restart, crash or redeploy inside the 30-minute window lost the timeout. The saga then stayed
  `AwaitingPayment` forever: the attempt (and any order) stayed `AwaitingPayment`, and the coupon redemption stayed
  `Reserved`, because it is released only on `OrderCancelled`. A limited code was burnt by an abandoned checkout.
- With more than one replica, only the replica that scheduled a timeout could fire it.
- Nothing swept for sagas that had missed their timeout.

## Options considered

1. **RabbitMQ delayed-message exchange plugin** (`UseDelayedMessageScheduler`). Rejected. The official `rabbitmq:4-*`
   images do not ship the plugin, so bare-run infra, compose, Helm, the CI service containers and every Testcontainers
   broker would need a custom image or a plugin download at start. The plugin also keeps delayed messages in a
   single node's local store (not replicated) and is documented as unsuited to large numbers of delayed messages.
2. **Quartz ADO.NET job store** (`MassTransit.Quartz` + `AddQuartzConsumers` + `UsePublishMessageScheduler`,
   Postgres store, clustering). Rejected. It needs 11 `QRTZ_*` tables, a serializer, clustering settings and a
   `quartz` queue. Quartz's `SchedulerRepository` is process-global, so the integration suite, which boots many service
   hosts in one process, would share or collide on schedulers (the reason the shared job scheduler stayed away from
   `MassTransit.Quartz`, see `Directory.Packages.props`). The ADO store is itself a Postgres poller, so it adds
   machinery without being more durable than option 3.
3. **A deadline on the saga row plus a sweep** (chosen). The timer's state is a Postgres column written in the same
   transaction that starts the saga. A recurring job finds the sagas past their deadline and sends them their expiry.
   It works the same in bare-run dev, compose, Helm, CI and Testcontainers, because all of them already have the
   saga's database. It adds no infrastructure and no package, and it stays on MassTransit 8.x APIs.

## Decision

1. **The deadline is data.** `CartSubmitted` sets `CheckoutState.ExpiresAt = CreatedAt + CheckoutStateMachine.PaymentWindow`
   (30 minutes) on the saga row. There is no scheduled message and no message scheduler on Ordering's bus any more.
   `MassTransit.Quartz` was removed.
2. **One timeout path.** The saga handles `CheckoutExpired` (correlated by order id) in `AwaitingPayment`. It publishes
   `OrderCancelled(orderId, "checkout timed out")` and finalizes, exactly as the scheduled timeout did. The compensation
   (order and attempt `Cancelled`, coupon hold released) is therefore unchanged. An expiry for a saga that has already
   finished finds no instance and is discarded (`OnMissingInstance(Discard)`), never faulted.
3. **The `checkout-expiry` job fires it.** `CheckoutExpiryJob` runs every minute (`0 * * * * ?`) through the shared
   scheduled-job pattern (mt6_3: Quartz cron, JobRun history, Scheduled-Job Manager in Mission Control, gated by
   `Scheduling:Enabled`). It calls `CheckoutExpirySweeper`, which:
   - takes `pg_try_advisory_xact_lock(hashtext('ordering.checkout-expiry'))` in its transaction. A replica that cannot
     take it skips the run, so only one sweeper works at a time, whatever the replica count or a rolling-update
     overlap. The lock is released at commit, or by Postgres if the process dies.
   - selects up to 500 `AwaitingPayment` sagas with `ExpiresAt <= now`, oldest first, and publishes `CheckoutExpired`
     for each through the EF transactional outbox. In the same transaction it stamps `ExpirySweptAt`.
   - re-sends an expiry only if the last one is older than 10 minutes (`ResendAfter`). A saga whose expiry is still in
     flight is not flooded. One that lost it (a faulted or dropped delivery) gets it again.
   A timed-out checkout is therefore cancelled within about a minute of its deadline, after any restart, on any replica.
4. **Attempts without a saga are never auto-cancelled.** An attempt and its `CartSubmitted` commit in one transaction,
   so an `AwaitingPayment` attempt with no saga means the saga has already finished and its follow-up message is not yet
   applied. That message may be `CheckoutCompleted` for a paid order (for example one parked in an error queue).
   Cancelling such an attempt could cancel a paid order, so the sweep only counts and logs these attempts for an
   operator.
5. **Observability** (meter `3commerce.ordering`, added in Ordering's `Program.cs`) for the stuck-checkout alerts of
   audit WP C3:
   - `ordering_checkout_expiry_swept_total` (counter): checkouts the sweep timed out.
   - `ordering_checkout_stuck_sagas` (gauge, per run): `AwaitingPayment` sagas whose expiry was sent at least 10
     minutes earlier and that still have not moved (counted before the run re-sends). A saga getting its first expiry
     is never counted, even after a long outage.
   - `ordering_checkout_orphan_attempts` (gauge, per run): `AwaitingPayment` attempts older than window + grace that
     have no saga.
   Each run that does something also logs a line. Expiries are logged at Information with the order ids. Stuck sagas
   and orphan attempts are logged at Warning.
6. **Rollout safety** (migration `DurableCheckoutTimeout`):
   - `ExpiresAt` is backfilled to `CreatedAt + 30 min` for sagas in flight at deploy time. Their in-memory timers die
     with the old process, and the first sweep cancels any that are already overdue.
   - The column's database default is `now() + interval '30 minutes'`, not year 1. A replica still running the previous
     build inserts sagas without the column, and a year-1 default would make the sweep cancel those new checkouts at
     once.
   - `TimeoutTokenId` stays as an unused column so that previous build can still load and save saga rows.
   - The old build's in-memory `CheckoutExpired` messages carry the same message type, so the new saga handles them on
     the same path.

## Consequences

- Restart-, crash- and redeploy-proof timeouts, correct under several replicas, with no infra change.
- Timing: a checkout is cancelled 0–60 s after its deadline, not exactly at 30:00. A payment that succeeds after the
  cancellation is WP A6's case (auto-refund, D1). This ADR only guarantees the same `OrderCancelled` the scheduled
  timeout produced.
- The sweep depends on the scheduled-job host being on (`Scheduling:Enabled`, default true). An operator who pauses
  `checkout-expiry` in the Job Manager pauses checkout timeouts. The integration tests turn scheduling off and call
  the sweeper directly.
- Ordering gains `JobRuns` and `ScheduleOverrides` tables (mt6_3), and Mission Control lists Ordering's jobs.
- Pinned by `CheckoutStateMachineTests` (unit, A3zt) and `CheckoutExpirySweepTests` (integration, A4lb): restart then
  sweep, resend interval, the lock held by another replica, and orphan attempts left alone.
