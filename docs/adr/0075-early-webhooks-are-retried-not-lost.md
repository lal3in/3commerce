# 0075 — A webhook that overtakes its payment is retried, never lost

Status: Accepted — implemented
Area: Payments / webhooks / messaging
Decided: audit 2026-12-03 remediation, work package A5 (audit messaging F3)
Touches: [0007](./0007-masstransit-rabbitmq-outbox-sagas.md) (consumer outbox), [0039](./0039-payment-provider-architecture.md) (PSP adapters, `/webhooks/{provider}`), [0044](./0044-self-hosted-redis-cache-ratelimit-idempotency.md) (webhook dedupe fast-path), [0074](./0074-checkout-idempotency.md) (checkout records the order first; Payments' re-attach path)

## Context

`AuthorizePaymentConsumer` called the PSP first and only then added the `Payment` row (Pending, with the intent id the PSP
returned). The row was saved inside MassTransit's EF **consumer outbox** transaction, which commits only after `Consume`
returns. With a saved card, `StripePaymentProvider.AuthorizeAsync` creates the intent with `Confirm = true,
OffSession = true`: the card is charged during that call, and Stripe may send `payment_intent.succeeded` before the call
even returns.

`PaymentEventProcessor` found no Payment for such an event, recorded it in `WebhookInbox` anyway and answered 200 —
"will not be reprocessed". The provider never sent it again, the payment stayed Pending, no sale was booked, no
`PaymentSucceeded` was published, and the checkout saga cancelled the order at the end of its payment window although the
card was charged. The dev `/dev/simulate-payment` hook had the same flaw: a simulate fired before the row existed burned
the event id `evt_sim_{intent}`, so every retry was then a "duplicate".

Every provider's webhook goes through the same `POST /webhooks/{provider}` → `ParseWebhook` → `PaymentEventProcessor`
path (Stripe for real; PayPal, Afterpay and Polar as signature-verified skeletons; the mock/fake providers parse nothing
and use the dev hooks), so the fix belongs in the consumer and the processor, not in an adapter.

## Decision

1. **The Payment exists before money can move.** The consumer commits the Payment — Pending, `PaymentIntentId` empty,
   every amount, the method, the settling PSP and the instrument — in a transaction of its OWN (a fresh DI scope's
   context) BEFORE it calls the PSP. When the PSP answers, the intent id is written in another own transaction, and only
   into an empty column (a webhook may have attached it already, step 3). The consumer's outbox context only READS the
   Payment: writing the same row there too would wait on the lock its own still-open transaction holds.
   - The PSP is always asked with the parameters persisted on the row (amount, currency, customer, card,
     `SetupFutureUsage`) under the order's idempotency key, so a first call, a MassTransit redelivery and an ADR-0074
     re-attach are byte-for-byte the same request and the PSP returns the same intent. A row whose intent was never
     written (a crash between the two commits) is completed by the redelivered authorization.
   - A concurrent second authorization of the same order loses the insert on the unique `(OrderId) WHERE Kind = Order`
     index and re-attaches to the winner's row.
   - If the PSP answers a DIFFERENT intent for the same key (it forgot the key — Stripe keeps keys 24 h, ADR-0074
     re-attaches only within 12 h) the recorded intent is kept and the mismatch error-logged; the other intent's events
     park unmatched (step 4) and alert.
2. **Read your own reads fresh.** The order's Payment is looked up in its own context, not the consumer's outbox
   context: that transaction may hold a snapshot older than a row a concurrent authorization just committed.
3. **An event can carry its order.** `PaymentWebhookEvent` gains an optional `OrderId`. Stripe fills it from the
   intent's `metadata.order_id` (set by `AuthorizeAsync` all along) for `payment_intent.*` events. When no Payment carries
   the event's intent, the processor attaches the intent to that order's checkout Payment — only one whose intent id is
   still EMPTY, never one that already has another intent — and processes the event on its first delivery.
4. **An event for an unknown intent is never recorded as processed.** When no Payment carries the intent, no order
   matches, and it is no renewal / usage charge attempt (those have no Payment until settled and keep their old
   handling), the processor does NOT write the inbox row. It parks the event in `payments."UnmatchedWebhookEvents"`
   (`EventId`, `PaymentIntentId`, `Kind`, `FirstSeenAt`, `LastSeenAt`, `Attempts`) and returns `Deferred`; the endpoint
   answers **409** problem+json "Payment not known yet". Every provider redelivers a non-2xx (Stripe for up to 3 days with
   back-off). The redelivery after the intent id is written books the event exactly once (the inbox row is the
   exactly-once guarantee, unchanged) and deletes the parked row.
   - **409, not 503:** nothing is wrong with the service, and the HTTP 5xx SLO alert (`tc-http-5xx-rate`) must not fire
     on events that are merely early or foreign.
   - **Bounded:** `Payments:Webhooks:UnmatchedRetryWindowHours` (default **24**) after its first delivery an event is
     accepted unmatched — inbox-recorded, answered 200, error-logged ("recorded UNMATCHED — reconcile it with the
     provider") — so an event that was never ours (another integration on the same PSP account) stops coming back.
     Parked events the PSP stopped redelivering (unseen for a whole window) are purged on the next deferral (≤ 100 per
     delivery, each error-logged), so the table holds only the live backlog without a job. `0` restores the old
     accept-at-once behaviour.
   - The dev hooks answer the same way: `/dev/simulate-payment` and `/dev/simulate-chargeback` return 409 for an unknown
     intent instead of burning the event id, so the dummy-data seed's retry loop now actually settles a racing payment.
5. **Metrics (meter `3commerce.payments`, for the audit C3 alerts):** `payments_webhook_unmatched_total{outcome}` —
   `deferred` (409 answered), `resolved` (matched on a later delivery), `accepted` (window over), `expired` (purged
   unseen) — and the gauge `payments_webhook_unmatched_backlog` (parked events, as of the last change). Page on any
   `accepted` or `expired`: each may be a captured payment that never reached its order.

Rejected:
- **Only (a), the 409 safety net.** It closes the race but keeps money moving before anything is recorded: a crash
  after the charge left no trace of the attempt in Payments, and the window lasted the whole consume + outbox commit.
- **Only (b), the pre-persisted row.** The intent id is unknown until the PSP answers, so a webhook in that gap still
  finds nothing unless the PSP echoes our order — Stripe does, the others may not.
- **Generating the intent id ourselves / looking intents up at the PSP on a miss.** Not possible with Stripe (it mints
  the id), and a synchronous PSP read inside the webhook handler adds a failure mode to the trust boundary.
- **A scheduled sweep for parked events.** The PSP's redelivery IS the retry; the purge rides the next deferral.

## Consequences

- A success webhook that lands mid-authorization is booked — on its first delivery when the PSP echoes the order
  (Stripe), on a redelivery otherwise — and still exactly once. The saga confirms the order instead of cancelling it.
- A checkout Payment can briefly carry an empty `PaymentIntentId`. If the PSP call throws (a decline, an outage) the
  row stays Pending with an empty intent for that order — an honest record that an authorization was attempted; the
  checkout itself is cancelled by Ordering (ADR-0074 § 5). Voiding Pending payments of cancelled orders is audit WP A6.
- Renewal and usage charges keep booking from the PSP's synchronous answer; their early webhooks now also park and
  match on redelivery instead of being dropped.
- New table + migration `UnmatchedWebhookEvents` (platform-scoped like `WebhookInbox`: webhooks carry no tenant, no RLS).
- Pinned by `EarlyWebhookTests` (unit: park/409 + redelivery once, order-reference attach, no takeover of a recorded
  intent, window accept, configurable window, purge, attempt events, pre-persist before the PSP call, completion of an
  intent-less row), `StripeDisputeWebhookTests` (order id from metadata), `EarlyWebhookRaceTests` (integration: real
  Postgres + the real consumer inside the EF consumer outbox, the webhook delivered from inside the PSP call) and
  `MoneyFlowTests` (409 problem+json over HTTP).
