# 0094 — Concurrent changes to one payment cannot double-book

Status: Accepted — implemented
Area: Payments / ledger / money
Decided: audit 2026-12-03 remediation, work package E1 (audit money F1, F2, F5, and the lost `RefundedMinor` update A7 noted)
Touches: [0014](./0014-stripe-only-v1-double-entry-ledger.md) (the ledger and the single refund path), [0075](./0075-early-webhooks-are-retried-not-lost.md) (409 for an event that must be redelivered), [0076](./0076-payments-for-cancelled-orders-are-refunded.md) (the `Payment.Status` concurrency token — amended by § 3 here), [0077](./0077-rma-refund-tax-and-reversal-attribution.md) (refund and chargeback reversals), [0091](./0091-payments-admin-bound-to-the-callers-tenant.md) (refunds bound to the payment's tenant)

## Context

Three ways to book the same money twice, re-verified on develop `dfe9c5f6`:

- **F1 — two dispute events at once.** Stripe sends `charge.dispute.created` and `charge.dispute.funds_withdrawn`
  together, under distinct event ids, so both pass the `WebhookInbox` dedupe. Both mapped to `EnsureDisputeReversedAsync`,
  which checked `AnyAsync(Reference == "{order}:chargeback")` and then inserted. `JournalEntries.Reference` was not unique.
  The same shape held for a reinstatement (`…:chargeback-reinstate`), which Stripe sends with `charge.dispute.closed` (won).
  ADR-0076 had since made `Payment.Status` a concurrency token. That already stopped the common case, because both
  deliveries move the payment Succeeded → Disputed (or back) and the later UPDATE matches no row. It did not stop a race
  where the status does not change (a reinstatement on a charged-back payment), it did not stop a dispute that raced a
  partial refund, and the loser was answered 500.
- **F2 — refunds after a dispute.** `ExecuteRefundConsumer` refused only Pending and Failed payments. A chargeback reverses
  whatever is still un-refunded but does not count in `RefundedMinor`, so a refund of a disputed payment reversed the same
  gross a second time, and on a rail without a PSP-side cap paid it out twice. A voided payment was never captured.
- **F5 (+ A7) — two refunds at once.** The consumer read the remaining balance, called the provider, and only then wrote
  `RefundedMinor`. Under the consumer outbox's REPEATABLE READ, the second of two concurrent refunds failed with `40001`
  at its save, after its provider refund had gone out. Its retry then failed the remaining-balance check and published
  `RefundFailed` for money the provider had already returned. Under READ COMMITTED the second write would simply have
  overwritten `RefundedMinor` (the lost update).

## Decision

1. **A refund locks its payment before it asks the provider (F5, A7).** `ExecuteRefundConsumer` resolves the payment's id,
   takes `SELECT … FOR UPDATE` on its row (`PaymentRowLock`), re-checks the refund id, and only then loads the payment,
   checks its status and remaining balance and calls the provider. A concurrent refund of the same payment waits on the
   lock. Under the consumer outbox's REPEATABLE READ, the lock raises `40001` for a row changed after the snapshot, so the
   message is retried and the retry decides on the committed balance: it is applied on top, or refused with
   `AmountExceedsRemaining`. Either way this happens before any provider call. The lock lives inside a transaction. The
   consumer outbox provides one, and the consumer opens its own when it runs without the outbox. It is a no-op on EF
   InMemory. The provider call now happens while the row lock is held. That is acceptable: refunds of one payment are
   rare, Stripe answers in about a second, and a webhook for that payment waits for the refund to commit.
2. **Disputed, charged-back and voided payments are not refundable (F2).** The consumer refuses Disputed and Chargeback
   with a new `RefundFailureReason.PaymentDisputed = 4` (an additive contract change) and a sentence the operator sees.
   The RMA saga stores `"{Reason}: {Detail}"`, and the RMA queue shows it. Voided is refused as `NoCapturedPayment`, with
   "voided before it was captured". `POST /admin/refunds` says so at once: **409** problem `errorCode:
   payment_not_refundable` (+ numeric `paymentStatus`), checked after the tenant check and before the idempotency guard.
   The Subscriptions page shows the problem detail. A won dispute (funds reinstated) moves the payment back to Succeeded,
   so it becomes refundable again. Rejected instead: subtracting the disputed gross from the remaining balance. Stripe
   itself refuses to refund a disputed charge, and while a dispute is open the network holds the money. A refund at that
   point is never what the operator means.
3. **A webhook that loses a race is answered 409, and the database stops a second reversal (F1).**
   - A named partial **unique index** `IX_JournalEntries_DisputeReference` on `Reference WHERE Reference LIKE
     '%:chargeback' OR Reference LIKE '%:chargeback-reinstate'`. It is partial because sale, refund, RMA COGS and
     carrier-label references were not audited for legitimate reuse; a full unique index is left for later.
   - `Payment.RefundedMinor` becomes an EF concurrency token next to `Status`. A dispute reverses what is still
     un-refunded, so a chargeback computed before a partial refund committed would reverse that refund a second time.
   - `PaymentEventProcessor.ProcessAsync` catches a `DbUpdateConcurrencyException`, or a 23505 on that index. It clears
     the change tracker (the inbox row, the reversal and the staged outbox messages were never committed) and returns
     the new `WebhookOutcome.Conflicted = 6`. The endpoint answers **409** problem "Concurrent payment update". The
     provider redelivers it, and the redelivery finds the winner's reversal and books nothing more. It records the
     event's own sub-status, for example FundsWithdrawn after Created.
   - This amends ADR-0076 § 6: the success-vs-cancel race also answers 409 now, no longer 5xx. It is an expected race,
     not a fault, so it must not trip the 5xx SLO (the ADR-0075 reasoning). Metric `payments_webhook_conflict_total{kind}`.
   - The webhook path keeps the optimistic tokens and takes no row lock, as ADR-0076 chose: it writes the payment, the
     inbox row and the journal entry in one `SaveChanges`.
4. **The migration does not fail on a ledger that already holds a duplicate** (`DisputeReferenceUnique`). Before it
   builds the index, it gives every later copy of a dispute reference (by `CreatedAt`, `Id`) the suffix `#dup-{id}`, and it
   raises a WARNING with the count. The amounts are untouched. Such a copy is a real posting, an over-reversal, which only
   a reversing entry corrects. It stays visible for an operator, and a later reinstatement (`SingleOrDefault` on the
   reference) reverses exactly the first copy. The ledger is append-only (`trg_entries_append_only`), so that one trigger
   is disabled around the single UPDATE, as `LedgerLineCurrency` did for its backfill. On a ledger without duplicates the
   step changes nothing.

## Consequences

- One dispute books one chargeback, and one reinstatement books one reversal, whatever arrives together. Two refunds of
  one payment reach the provider only when both fit, one after the other, and `RefundedMinor` is always their sum.
- A rare 409 on a dispute webhook is normal (Stripe's pairs). A steady `payments_webhook_conflict_total` on one payment
  is worth a look.
- An operator refunding a disputed order gets a clear refusal instead of a silent double reversal. Support must wait for
  the dispute's outcome.
- `Payment.RefundedMinor` is a concurrency token. Code that changes a payment loaded earlier in another context, or a
  test fixture's stale entity, now also fails on a refunded-amount change. Load, change and save a payment in ONE context.
- Not covered: a reference other than a dispute's is still not unique, and refunds through other rails rely on their own
  idempotency keys (the refund id), as before.
- Pinned by `RefundRefusalTests` (unit: Disputed, Chargeback and Voided refused without a provider call, a won dispute
  refundable again, the lost-race classification, the 409 answer) and `PaymentsConcurrencyTests` (integration, real
  Postgres and the real migrations, races made deterministic: two dispute events book one chargeback; two reinstatement
  events book one reinstatement; a status-unchanged reinstatement race is stopped by the unique index; a second dispute
  reference is refused by the database; the migration re-references a pre-existing duplicate; a dispute that raced a
  partial refund books only the remainder; two refunds through the real consumer in the consumer outbox are both
  applied, or the second is refused, with exactly one provider call; the ledger balances). The negative control
  (without the lock and the token) fails the overflow-refund and dispute-vs-refund cases.
