# 0074 — Checkout records the order before it charges, and a retry with the same Idempotency-Key re-attaches

Status: Accepted — implemented
Area: Checkout / payments / messaging
Decided: audit 2026-12-03 remediation, work package A4 (audit money F23, messaging F14)
Touches: [0007](./0007-masstransit-rabbitmq-outbox-sagas.md) (the checkout saga), [0039](./0039-payment-provider-architecture.md) (Payments / PSP adapters), [0052](./0052-coupon-codes-and-redemption-limits.md) (coupon hold), [0073](./0073-durable-checkout-timeout.md) (the durable payment window)

## Context

`POST /checkout` asked Payments to authorize (`AuthorizePayment`, request/response) FIRST, and only afterwards wrote the
`CheckoutAttempt`, published `CartSubmitted` (which starts the saga) and cleared the cart. The order id — and with it
the payment idempotency key — was a fresh UUIDv7 on every request, and the endpoint had no `Idempotency-Key`.

With a saved card, `StripePaymentProvider.AuthorizeAsync` creates the intent with `Confirm = true, OffSession = true`:
the card is charged the moment Payments asks Stripe. So:

- **(a) Timeout.** A `RequestTimeoutException` (a slow PSP, or Payments' outboxed response arriving late) answered 503
  "nothing was booked … retry" — but Payments may already have charged. The retry made a NEW order id and charged again.
- **(b) Double submit.** Two concurrent submits read the same cart and both charged; the second then failed at the
  cart clear (`DbUpdateConcurrencyException`) after charging.
- **(c) Any failure after authorizing** (a `SaveChanges` error, a crash) left a captured, ledger-booked payment with no
  attempt, no saga and no order. Its success webhook books a Sale and a `PaymentSucceeded` nobody correlates.

Unrelated but found on the way: the `existing` branch of `AuthorizePaymentConsumer` (a retried authorization for an
order that already has its Payment) re-created the intent under the same key WITHOUT `SetupFutureUsage`, so Stripe would
refuse the reused key whenever the first call had asked to save the card.

## Decision

1. **The checkout is recorded before any money can move.** After every gate has passed (and the coupon is reserved),
   checkout commits — in ONE transaction, through the EF bus outbox — the `CheckoutAttempt` (`AwaitingPayment`,
   `PaymentIntentId` empty), `CartSubmitted` (its `PaymentIntentId` is empty from now on; the saga correlates by order
   id) and the cart clear. Only then is `AuthorizePayment` sent. Whatever happens next, a charge always lands on a
   recorded order whose saga confirms it on `PaymentSucceeded`, or cancels it when the payment window runs out
   (ADR-0073). When Payments answers, checkout fills the intent id in on the attempt (and on the order, should a fast
   webhook already have confirmed it) — a guarded column fill-in, `WHERE PaymentIntentId = ''`.
2. **One checkout of a cart at a time.** The section from reading the cart to committing the attempt runs under a
   Postgres SESSION advisory lock keyed by the cart owner (`pg_advisory_lock(hashtext('ordering.checkout-cart'),
   hashtext('user:<id>' | 'cart:<cookie>'))`, `CheckoutCartLock`), released before Payments is called. A session lock
   rather than a transaction lock because the coupon reservation inside the section runs its own transaction. A second
   submit therefore reads the cart only after the first cleared it. If the lock were ever bypassed, the commit itself
   is the backstop: deleting already-deleted cart lines (concurrency conflict) or a duplicate (cart, key) (unique
   violation) rolls the whole request back — nothing of it reached Payments — and it answers 409 `CheckoutInProgress`
   (23), or re-attaches when its key won.
3. **`Idempotency-Key` (optional header, ≤ 200 printable ASCII).** Stored on the attempt with the cart id; unique per
   `(CartId, IdempotencyKey)`. The payment idempotency key stays the ORDER ID, so it is the same on every retry. A
   request whose key the cart already used **re-attaches** (`CheckoutIdempotency.Decide`), before the cart is even read:
   - attempt `AwaitingPayment` and at most 12 h old → re-send the attempt's STORED `AuthorizePayment`
     (`AuthorizePaymentJson`, the exact message of the first try), so Payments' `existing` branch re-uses its Payment
     and the PSP sees identical parameters under the same key → 201 with the same body and intent;
   - attempt `Confirmed` → 201 with the attempt's own result, `clientSecret` null, without asking Payments;
   - attempt `Cancelled` (or older than 12 h) → 409 `CheckoutClosed` (24): the key is spent.
   Every re-attached 201 carries `Idempotent-Replayed: true`. 12 h stays well inside Stripe's 24 h key memory — past it
   a re-send would be a NEW intent. A client without a key still gets 1–2 (no double charge), just no re-attach.
   Generated deterministically instead (a hash of tenant + cart + key as the order id) was rejected: ids are UUIDv7
   (time-ordered), and the attempt row has to exist before the PSP call anyway, so it is the natural key → order map.
4. **A timeout is not "nothing was booked".** `PaymentUnavailable` (16) stays a 503, now with `orderId`, `retryable`
   (true with a key) and `Retry-After: 2`, and a detail that says the order may already be placed and that submitting
   again will not charge twice. The coupon hold stays with the order (the saga releases it on cancellation).
5. **A refused authorization ends the checkout.** A `RequestFaultException` (Payments refused — a declined saved card,
   no settling account …) cancels the attempt at once, publishes the Ordering-internal `CheckoutAuthorizationFailed`
   (the saga publishes `OrderCancelled("payment not authorized")`, discarded for a finished saga), releases the coupon
   hold and, if the cart is still empty, puts the attempt's lines back (slug/image from `ProductCopy`). That runs in
   a fresh DI scope (a fresh bus outbox). Answer: 402 `PaymentNotAuthorized` (25); the client checks out again with a
   NEW key.
6. **Payments' re-attach path re-uses the first call's parameters**, `SetupFutureUsage` included.

Clients: the storefront mints one key per checkout page render (`crypto.randomUUID()`) and posts `<key>:<attempt>`,
bumping `attempt` after every answer except a 503 `PaymentUnavailable` — so a retry after a timeout re-attaches and a
submission after a refusal is a new checkout. The e2e helpers, `dev-dummy-data.sh` and the live L16/L16b checks send a
key; the seed and the portal helper retry a 503 with the SAME key.

## Consequences

- A checkout retry, a lost answer or a double click can no longer charge twice, and no charge can arise without a
  recorded order: the orphan of F23 (c) is closed for checkout. A charge for a checkout that is later CANCELLED (a
  late webhook after the payment window, or a PSP that charged despite reporting a fault) is still possible — that is
  audit WP A6 (D1: book the sale, then auto-refund it; Payments consumes `OrderCancelled`). The hook is
  `OrderCancelled` with reason `"payment not authorized"` / `"checkout timed out"`.
- A shopper whose authorization timed out and who never retries still gets the order if the payment went through (the
  saga confirms it), or a cancellation after 30 minutes if it did not.
- Holding a pooled connection with a session lock: the lock is released explicitly (also on dispose and on every early
  return); a failed release closes the connection, and Npgsql's pooled-connection reset (`DISCARD ALL`) or the end of
  the session drops it. The section includes the ≤ 10 s shipping-quote request, so a concurrent submit of the SAME cart
  may wait that long; different carts never contend.
- New refusal codes 22–25 (numbers, append-only); `CartSubmitted.PaymentIntentId` is empty on every new message —
  consumers must not rely on it (only the saga reads it, and only stores it).
- Pinned by `CheckoutIdempotencyTests` (unit: key rules, re-attach decision; integration: same-key retry = one Payment
  and one sale, concurrent submits with one / different / no key, a lost Payments answer then a re-attaching retry on a
  second Ordering replica, a refused authorization), `CheckoutStateMachineTests` (empty intent id,
  `CheckoutAuthorizationFailed`), `OrderingProblemsTests` (codes, statuses) and live L16b.
