# 0096 — Subscriptions renew, cancel and refund safely

Status: Accepted — implemented
Area: Payments / Entitlement / Identity / Admin / money
Decided: audit 2026-12-03 remediation, work package E3 (audit money F13 remaining parts, F14, F21; decision default D2)
Touches: [0025](./0025-pdp-pep-dynamic-rbac.md) (PDP/PEP), [0057](./0057-subscription-renewal-price-and-introductory-promotions.md) (renewals, dunning, the pay page), [0041](./0041-per-store-order-costs-chargebacks-and-estimated-margin.md) (a Payment per renewal), [0076](./0076-payments-for-cancelled-orders-are-refunded.md) (orphan refunds, `CancelAsync`), [0085](./0085-step-up-mfa-enforced.md) (step-up), [0091](./0091-payments-admin-bound-to-the-callers-tenant.md) (tenant binding), [0094](./0094-concurrent-payment-changes-cannot-double-book.md) (refund row lock)

## Context

Re-verified on develop `ae65a5dc`. ADR-0091 had already bound the subscription admin endpoints to the caller's tenant.
What was left:

- **F13: the operator's Renew.** `POST /admin/subscriptions/{id}/renew` charged the card at once. It had no PDP
  permission, no step-up, no `Idempotency-Key` and no due check, so every click charged a period and advanced the
  subscription. A double click billed two periods. The Admin console sent the same fixed key `renew-{id}` every time, but
  the server ignored it. The audit entry was written in a second `SaveChanges` after the money had committed. Also: a
  **cancelled** subscription was charged first and refused only afterwards (`Subscription.Renew` threw after the provider
  had taken the money), so the money was taken and nothing was booked.
- **F14: a renewal paid twice was never recorded.** A renewal attempt that needs 3-D Secure leaves an open intent. A
  scheduled retry, the customer's pay page or an operator then opened a new attempt without cancelling it. When the
  customer completed the old one too, `SettleAttemptAsync` found the period closed and only logged "refund manually".
  There was no journal entry and no `Payment` row, so the cash at the PSP exceeded the ledger and no refund path could
  reach it.
- **F21: a refunded or charged-back subscription kept renewing.** Nothing consumed `RefundCompleted` or
  `PaymentChargedBack` for subscriptions, and Entitlement only consumed `OrderConfirmed`. A customer who was fully refunded,
  or who won a chargeback, was charged again next period, off-session, on the same card.

## Decision

1. **Renew and Cancel need `subscription.manage`** (new registry permission, High risk). The Administrator role holds it
   (every tenant permission), Finance gets it, and MasterGlobal principals hold everything. Without it the answer is 403
   `permission_denied` with a Denied audit entry, through the `PermissionGate` PEP.
2. **Renew moves money, so it is gated like a refund.** In order, each gate runs before anything is charged or stored under
   the key:
   - `Idempotency-Key` required (400);
   - the permission;
   - a fresh step-up (ADR-0085, action `payments.subscription.renew`);
   - the acting tenant (ADR-0091);
   - **one renewal of a subscription at a time**: `SubscriptionChargeLock`, a session advisory lock
     `pg_try_advisory_lock(hashtext('payments.subscription-charge'), hashtext(id))` on the request's connection, held
     across the renewal's several commits. A concurrent Renew is answered 409 `renewal_in_progress`.

   Then, under the idempotency guard (`subscription-renew:{id}:{key}`, body `{id, billEarly}`; a replay returns the
   stored answer):
   - a cancelled subscription is 409 `subscription_cancelled` and is never charged. The Development renew and the
     charge path itself refuse a cancelled subscription before any provider call too;
   - an Active or Trialing subscription whose period has not ended (`Subscription.IsBillingEarly`) is 409
     `renewal_not_due` (+ `currentPeriodEnd`) unless the operator confirms with **`?billEarly=true`**. A past-due period
     is owed, so it is charged without the confirmation.

   Cancel needs the permission but no step-up: it stops money moving.
3. **The audit entry commits with the money.** `SubscriptionService.RenewForOperatorAsync` and `CancelAsync` take a
   `beforeCommit` callback that runs after the charge (or the cancellation) and before the `SaveChanges` that commits its
   outcome: the renewal row and its ledger entry, or the dunning. The audit publish (bus outbox) rides that same commit. The
   attempt and the pinned amount still commit before the provider call, by design (ADR-0057).
4. **An earlier 3-D Secure intent is cancelled before a new attempt** (`VoidOpenAttemptsAsync`, every charge path:
   nightly, scheduled retry, pay page, operator). Every unsettled attempt of the subscription whose outcome is
   `RequiresAction` is cancelled at the provider, using `IPaymentProvider.CancelAsync(intent, "void-{attemptKey}")`
   from ADR-0076.
   - `Cancelled`: the attempt becomes `Cancelled`.
   - `AlreadySucceeded` for the **current** period: the period is settled from that attempt (renewal, ledger entry,
     Payment row), and nothing new is charged.
   - `NotCancellable` (still processing): no new charge. The subscription stays past due with reason `Error` and no
     customer email, and the intent's final event decides.
   - Cancel (the operator's, and the reversal in § 6) also cancels open intents. There, `AlreadySucceeded` and
     `NotCancellable` are left to the final event, which § 5 catches.
5. **A success for a closed period is booked, then refunded** (D1 / the ADR-0076 pattern). A closed period is one settled
   by another attempt, or one whose subscription is cancelled. `SettleAttemptAsync`:
   - books a Sale of its own under `renew-{subscriptionId}-late-{attemptId:N}`. It uses the period's pinned tax split
     when that matches the charged amount, and the OSS destination it was pinned with;
   - adds a `Payment` of kind Renewal carrying that reference and the intent, so the refund path and the dispute webhooks
     can reach it;
   - in the same unit of work, publishes `RefundRequested` for the whole amount. The refund id is derived with
     `CancelledOrderPayments.RefundIdFor(payment.Id)`; the request carries `Kind = Cancellation`,
     `RequestedBy = system:orphan-payment`, `ChargeReference` and the subscription's `TenantId`;
   - records the audit entry `payments.payment.orphan_refund` and counts
     `payments_orphan_payment_refunded_total{trigger="renewal_period_closed"}`. The existing alert fires on any increase.

   The period is not touched: no renewal row, no `SubscriptionRenewalSettled`, no invoice. Ordering ignores a
   `RefundCompleted` with a charge reference. The step is idempotent: a redelivery finds the payment and books nothing
   more. `ExecuteRefundConsumer` executes the refund once (keyed by the refund id) under its row lock (ADR-0094).
6. **A full refund or lost chargeback ends the recurring purchase (D2).** A new Payments consumer,
   `PaymentsSubscriptionReversalConsumer` (named for its service, ADR-0060), handles two events:
   - `RefundCompleted` with `FullyRefunded`; the payment is found through the refund row's intent;
   - `PaymentChargedBack` (a lost dispute); the payment is found by its intent.

   It acts on:
   - **an order's checkout payment:** every subscription of the order (any status);
   - **a renewal's own charge:** its subscription only. A closed-period charge (§ 5) is excluded, because its refund ends
     nothing.

   Each subscription not yet cancelled is cancelled, its open intents are cancelled (§ 4), and a system audit entry
   `payments.subscription.cancel_reversed` is recorded. Then `EntitlementsRevoked(TenantId, OrderId, Lines?, Reason,
   RevokedAt)` is published. This is a new additive contract: `Lines` null means every entitlement of the order, and a
   renewal charge sends only its subscription's product line; `Reason` is `refunded` or `charged_back`. All of this
   commits in one unit of work. A partial refund, a usage charge and an order with no subscription change nothing.
   - Entitlement's `EntitlementRevocationConsumer` cancels the matching active entitlements of that order and tenant. It
     is idempotent.
7. **Admin console.** A Renew of a period that has not ended first arms an explicit "Confirm: bill early (amount)" step;
   the server's 409 `renewal_not_due` arms it too, if the page was stale. Each confirmed action is sent under ONE fresh
   key, which the step-up dialog re-sends unchanged. Renew and Cancel are disabled, with a tooltip, without
   `subscription.manage`, and a cancelled row offers neither.

## Rejected

- **Reuse `payment.refund` for Renew.** Renewing charges a customer, and refunding pays one back. An operator who may give
  money back should not, by that grant, be able to take it.
- **Only the idempotency key against a double click.** The guard is check-then-act, so two requests with the same key at
  once both pass it. The attempt key's unique index would stop the second charge, but only with a 500 after a half-written
  attempt. The advisory lock answers that case cleanly.
- **Flag the subscription for an operator instead of cancelling (F21).** D2 chose cancellation. A refunded customer
  charged again is the failure being fixed, and a merchant can sell a new subscription.
- **Ignore a late success for a closed period, or refund it off-ledger.** The PSP moved money twice (charge and refund),
  so the ledger must show both, or reconciliation against the PSP breaks (ADR-0076).
- **Cancel a full-refunded renewal's subscription only for order payments.** The work package asked for renewal charges
  too. A full refund of the latest period is the customer saying "I didn't want this renewal".

## Consequences

- A double click, two operators, or a replayed request charge once. Billing early is always an explicit operator
  decision and is visible in the audit summary ("billed early").
- A renewal the customer pays twice is booked and refunded automatically, and the PSP, the ledger and the customer end
  even. Each case increments the orphan-refund counter.
- Refunding a renewal charge in full now cancels its subscription. The E2E spec `subscription-charge-refund` asserts it,
  so on a long-lived dev database each run consumes one seeded subscription; the spec skips when none is left.
- Tenants created before this change get `subscription.manage` on their built-in Administrator and Finance roles at the
  next seed. Built-in roles are re-applied from the code template (ADR-0025).
- Not covered:
  - the entitlement revocation runs only when the entitlement already exists. A revocation that overtakes `OrderConfirmed`
    leaves the access issued afterwards active. This is unlikely, since a refund follows a confirmed order;
  - the pay page and the nightly job do not take the advisory lock; the attempt key's unique index still protects them.
- Pinned by:
  - `SubscriptionRenewSafetyTests` (unit, 12): bill early, cancelled, the audit in the same save, voiding a 3-D Secure
    intent (cancelled, already succeeded, still processing), a closed-period success booked and refunded once with the
    ledger balanced (settled elsewhere, cancelled), a full refund or lost chargeback cancelling and revoking, a partial
    refund doing nothing;
  - `SubscriptionDunningTests` (the closed-period test now books and refunds);
  - `EntitlementRevocationTests`;
  - integration: `SubscriptionRenewEndpointTests` (key, permission, `renewal_not_due`, a concurrent double click
    charging once, audit on the timeline, cancelled), `SubscriptionRenewalDunningTests` (the earlier intent cancelled
    before the retry), `RecurringChargeRefundTests` (a full renewal refund cancels the subscription),
    `DigitalFulfilmentTests` (revocation over the bus), `PaymentsTenantBindingTests`;
  - E2E: `e2e-admin/subscription-charge-refund.spec.ts`.
