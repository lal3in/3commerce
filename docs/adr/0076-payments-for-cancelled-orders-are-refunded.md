# 0076 — A payment for a cancelled order is voided, or booked and refunded automatically

Status: Accepted — implemented
Area: Payments / checkout / money
Decided: audit 2026-12-03 remediation, work package A6 (audit money F7 and the orphan path of F23; decision default D1)
Touches: [0014](./0014-stripe-only-v1-double-entry-ledger.md) (the ledger and the single refund path), [0039](./0039-payment-provider-architecture.md) (PSP adapters, keyed registry), [0073](./0073-durable-checkout-timeout.md) (the payment window), [0074](./0074-checkout-idempotency.md) (checkout records the order first; refused authorizations), [0075](./0075-early-webhooks-are-retried-not-lost.md) (the Payment row before the PSP call)

## Context

A checkout ends with `OrderCancelled` when its payment window runs out (ADR-0073), when its payment fails, when its
authorization is refused (ADR-0074 § 5, `"payment not authorized"`), or when an operator cancels an unpaid order. The
saga finalizes, Ordering marks the attempt or order Cancelled, and the coupon hold is released.

Nothing in Payments consumed `OrderCancelled`, so:

- the PSP intent stayed open. A shopper could still pay it (Stripe lets a declined card be retried on the same intent),
  and a saved-card charge that was in flight still went through;
- when that payment succeeded, `PaymentEventProcessor` booked the sale for ANY payment not already `Succeeded`
  (including `Failed`, `Voided` and even `Refunded`/`Disputed`) and published `PaymentSucceeded`. The saga was gone, so
  nothing confirmed the order. The customer was charged, the ledger showed a sale, there was no order and no
  fulfilment, and nothing refunded the money;
- ADR-0075 leaves a `Pending` payment with an EMPTY intent id when the PSP call throws; nothing ever closed it.

## Decision

1. **Payments records the cancellation.** `PaymentsOrderCancelledConsumer` (named for its service, ADR-0060: Ordering's
   `OrderStatusConsumer` also consumes `OrderCancelled`) adds a row to `payments."OrderCancellations"` (`OrderId` key,
   `Reason`, `CancelledAt`). It is platform-scoped, without RLS, like the payments it guards: `OrderCancelled` carries no
   tenant, and the row is keyed by order id. It is Payments' own state, so no other service is asked at webhook time.
2. **An open payment is voided.** The order's payment, if it is still `Pending` or `Failed`:
   - with an intent: `IPaymentProvider.CancelAsync(intent, "cancel-{orderId}")` is called on the provider that would settle
     it, resolved like a refund's provider (`RefundProviderResolver`, the keyed registry);
   - without an intent (the ADR-0075 case): the provider is not asked;
   - either way the payment becomes `Voided`, also when the provider answers that it can no longer cancel. The order is
     gone, so a success that still arrives is an orphan (point 3).

   `CancelAsync` is a new adapter method. It never throws for an intent that is already final. It answers `Cancelled`
   (now or already), `AlreadySucceeded` (the money moved) or `NotCancellable` (for example Stripe's `processing`, where
   the final webhook decides). Stripe calls `POST /v1/payment_intents/{id}/cancel` (reason `abandoned`, our idempotency
   key). On `payment_intent_unexpected_state` it reads the intent back and maps its status. Any other error propagates,
   so the consumer is retried and lands in its `_error` queue if the PSP stays down. The mock adapters and the PayPal,
   Polar and Afterpay skeletons answer `Cancelled`.
3. **A success for a cancelled order is booked, then refunded (D1).** The success case of `PaymentEventProcessor` now runs
   only for an OPEN payment (`Pending`, `Failed` or `Voided`). A success for a captured, refunded or disputed payment is a
   stale duplicate under another event id and books nothing. If the payment is `Voided` or its order is in
   `OrderCancellations`, the processor:
   - books the sale as usual, so the ledger matches the provider;
   - in the same unit of work (bus outbox) publishes `RefundRequested` for the whole unrefunded amount
     (`Kind = Cancellation`, `RequestedBy = "system:orphan-payment"`);
   - records an audit entry `payments.payment.orphan_refund`. Its tenant is the host default, like the admin refund
     endpoint's, until WP D1 binds tenants to payments;
   - counts `payments_orphan_payment_refunded_total{trigger="late_success"}`;
   - does NOT publish `PaymentSucceeded`.

   The refund runs through the one refund path (`ExecuteRefundConsumer`: provider refund + ledger reversal +
   `RefundCompleted`). Ordering's `RefundCompleted` handler only moves Confirmed orders, so the cancelled order stays
   cancelled. The failure and void events of a cancelled order publish no `PaymentFailed` either, because the saga has
   finished.
4. **A cancellation that arrives after the success also refunds.** If the success webhook beat `OrderCancelled` into
   Payments (the sale is booked, and the `PaymentSucceeded` reached a saga that had already finished), the consumer finds
   the payment `Succeeded` and requests the same refund (`trigger="order_cancelled"`).
5. **One refund, whatever finds it first.** The refund id is DERIVED from the payment id
   (`CancelledOrderPayments.RefundIdFor`): the payment's UUIDv7 with a fixed mask XOR-ed over its random bits, which keeps
   the timestamp, version and variant. Both paths and every redelivery therefore ask for the same refund.
   `ExecuteRefundConsumer` is idempotent on the refund id (the `Refunds` primary key), and the PSP refund uses the refund
   id as its idempotency key.
6. **The two writers of a payment's status cannot overwrite each other.** `Payment.Status` is an EF concurrency token. If
   the success webhook (Pending → Succeeded) and the cancel consumer (Pending → Voided) race, the later write fails: the
   webhook answers 5xx and is redelivered, and the consumer is retried. That attempt then sees the winner's status and
   takes point 3 or point 4. Without the token, a sale could be booked on a payment that was then overwritten to `Voided`
   and never refunded. *(Amended by [ADR-0094](./0094-concurrent-payment-changes-cannot-double-book.md): the webhook that
   loses now answers 409, not 5xx, and `RefundedMinor` is a concurrency token too.)*
7. **A cancelled order is never authorized.** `AuthorizePaymentConsumer` refuses an order in `OrderCancellations` before
   anything reaches the PSP: it throws `OrderCancelledException`, and the fault goes back to the requester. If the
   cancellation lands during the PSP call, the payment is already `Voided` when the intent id is written. The new intent
   is then cancelled at once and the authorization faults. ADR-0074's re-attach is unchanged: it re-sends only for an
   attempt still `AwaitingPayment`.
8. **Ordering never cancels a paid order.** The admin cancel endpoint used to refuse only `Confirmed`, so it could publish
   `OrderCancelled` for a `Delivered` or `Refunded` order. Point 4 would then refund a delivered order. It now refuses
   every status except `Pending`/`AwaitingPayment` (409, `PaidOrderNotCancellable` 2). The Admin UI already offered cancel
   only for those statuses.
9. **Metrics** (meter `3commerce.payments`, for the audit C3 alerts):
   - `payments_orphan_payment_refunded_total{trigger}` (`late_success` | `order_cancelled`): page or ticket on any
     increase. Each one is a customer who was charged for an order that does not exist;
   - `payments_cancelled_order_payment_total{outcome}` (`voided` | `voided_without_intent` | `already_succeeded` |
     `not_cancellable` | `refunded` | `none`).

   Each orphan is also logged at Warning with the payment, order, intent, amount and refund id.

## Rejected

- **Keep the cancelled saga alive to compensate** (a `Cancelled` state that handles `PaymentSucceeded`). The saga would
  have to live for the PSP's whole redelivery window (days), and the refund would still have to cross into Payments.
  The payment is Payments' fact, so Payments decides.
- **Refund without booking the sale** (cancel the charge off-ledger). The PSP moved money twice (charge, refund), so
  the ledger must show both, or reconciliation against the PSP breaks.
- **Ask Ordering at webhook time whether the order is alive** (synchronous read). This adds a failure mode inside the
  webhook trust boundary. Payments' own projection of `OrderCancelled` answers the question locally.
- **A row lock or advisory lock instead of the concurrency token.** The processor writes the payment, the inbox row and
  the journal entry in one `SaveChanges`. A conditional status transition there is exactly what the token gives, at no
  extra round trip.

## Consequences

- A customer charged after their checkout was cancelled gets the money back automatically, with no operator involved.
  The ledger shows the sale and its refund (balanced), the PSP shows one refund, and the order stays cancelled.
- **Not covered: a success for an intent Payments has no payment for at all.** Under ADR-0074/0075 every checkout
  charge has a recorded attempt and a Payment row before the PSP is called, so this means a foreign intent on the same
  PSP account, or a payment row that was lost. ADR-0075 still parks such an event, accepts it unmatched after 24 h and
  error-logs it. It is not auto-refunded: without a payment row there is no amount, currency or account to refund
  through the ledger, and refunding another integration's payment would be worse. It stays an alert for an operator.
- A `Voided` payment can now become `Succeeded` and then `Refunded` (the orphan path). Status transitions that race now
  fail loudly instead of overwriting each other: a webhook may see a rare 5xx, which the PSP redelivers.
- The skeleton PSPs (PayPal, Polar, Afterpay) only claim to cancel until they graduate. A real adapter must implement
  `CancelAsync` with the same "never throw for a final intent" contract.
- New table + migration `CancelledOrderPayments` (`payments."OrderCancellations"`). The concurrency token is a model
  change only (no column).
- Pinned by `OrphanPaymentRefundTests` (unit, real consumers on the test harness: cancel then a late success → sale +
  refund once, no `PaymentSucceeded`; a cancel of an open intent → voided, nothing booked; an intent-less Pending row
  voided without the PSP; a Failed payment's intent cancelled; AlreadySucceeded → refunded on success; a cancel after
  the success → the same refund id; duplicates refund nothing more; an authorization refused or cancelled mid-call),
  `ProviderCancelTests` (Stripe against a fake HTTP handler; mock adapters) and `MoneyFlowTests` (integration: checkout
  timeout → late success delivered twice → one sale + one refund, trial balance 0, attempt still Cancelled; an admin
  cancel of a delivered order is refused).
