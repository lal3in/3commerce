# 0095 — Usage metering is safe under concurrency

Status: Accepted — implemented
Area: Usage / metering / billing
Decided: audit 2026-12-03 remediation, work package E2 (audit messaging F5)
Touches: [0030](./0030-deferred-services-extracted.md) (the Usage service), [0090](./0090-rollback-pod-hardening-and-job-single-flight.md) (the per-job run lock), [0094](./0094-concurrent-payment-changes-cannot-double-book.md) (the same row-lock pattern for payments)

## Context

A usage balance (`usage."UsageBalances"`, one row per tenant, customer and meter) keeps its counters incrementally:
`UsedQuantity`, `BilledOverageQuantity`, the prepaid credit and the auto-load count, the payment hold and the period window.
Re-verified on develop `200b50c8`, every writer was a read-modify-write of that row with no lock and no concurrency token:

- `RecordAsync` (the HTTP record endpoint) read the balance, checked `CanAccept`, added the quantity, drew down the prepaid
  credit and saved, at READ COMMITTED. Two records for one customer and meter read the same total and the last writer won:
  usage was under-counted (under-billing), and two records that each fit the allowance cap together overran it.
- Its duplicate check, `AnyAsync(ReferenceId)`, ran before anything was locked, over a NON-unique index
  `IX_UsageRecords_TenantId_ReferenceId`. A client retry racing its original was recorded twice.
- The hourly period close (`CloseDuePeriodsAsync`) billed the unbilled overage and rolled the counters to zero, all due
  balances in one `SaveChanges`. A record racing it was either lost (the close wrote `UsedQuantity = 0` over it) or written
  back over the rolled period with `BilledOverageQuantity = 0`, so the old period's overage was billed a second time.
- Payments' charge outcomes (`ApplySettled/Failed/SkippedAsync`) change the prepaid credit and the hold. They run in the
  consumer outbox's REPEATABLE READ transaction, so their own UPDATE fails with `40001` when a record committed first — but
  a READ COMMITTED record that read before the consumer committed wrote its stale credit over the consumer's reversal.
- Also found: a blank reference (`" "`) was stored verbatim although it was never matched, and two first writes for a new
  customer both inserted a balance, and the loser failed with a 500 on the balance's unique key.

## Decision

1. **Every writer locks the balance row before it reads it** (`UsageBalanceLock`: `SELECT … FOR UPDATE` on
   `usage."UsageBalances"`, schema-qualified, ADR-0022), then loads or reloads the balance and decides on the committed
   state. That covers record, provision, auto-load configuration, bill-overage, the period close, the auto-load sweep, the
   three charge-outcome consumers and the payment-method-ready consumer, which locks all of a customer's balances in `Id`
   order so two writers of the same rows cannot deadlock. HTTP and job paths open their own READ COMMITTED transaction
   (`InTransactionAsync`); a consumer uses the consumer outbox's transaction. Under its REPEATABLE READ, the lock raises
   `40001` for a row changed after the snapshot, and the retry decides on the new state (as ADR-0094).
   - Records of one customer and meter queue on the row. Each sees the previous one's total: none is lost, and `CanAccept`
     is decided on the committed total, so the allowance cap holds.
   - The reference check runs again under the lock, so a retry of a record on the same balance finds its original.
   - The period close runs one short transaction per due balance, and re-checks `IsDueForClose` under the lock. A record
     racing it lands wholly before the close (billed with the closing period) or wholly after it (counted in the new one).
     A second close that waited finds the period rolled and bills nothing. Two runs of the job are already kept apart by
     the job's run lock (ADR-0090); this guards the row whoever runs it, and a record never waits for a whole sweep. The
     auto-load sweep does the same and re-checks `ShouldAutoLoad`.
   - A charge outcome reads the charge after the balance lock. Every writer of a charge holds its balance's lock, so the
     charge state it acts on (the one-time credit reversal) is the committed one.
   - A missing balance is inserted inside the transaction (a refused record rolls it back). When two requests insert it at
     once, the loser's insert fails on `IX_UsageBalances_TenantId_CustomerEmail_Meter`, EF rolls back to its savepoint, and
     the loser locks the winner's row instead.
2. **A reference counts once per tenant, enforced by the database.** `IX_UsageRecords_TenantId_ReferenceId` becomes unique,
   partial `WHERE "ReferenceId" IS NOT NULL`. The same reference on another of the tenant's balances shares no row lock, so
   only the index stops it. The loser's `23505` rolls its transaction back, and it answers like any duplicate: the balance
   as it stands, nothing counted. A blank reference is stored as no reference.
3. **`UsageBalance` carries an xmin row version** (`Version` shadow property; Npgsql maps it to the system column, no
   DDL). With every writer locking first it never trips; a future writer that forgets the lock fails with
   `DbUpdateConcurrencyException` instead of silently overwriting a count.
4. **The migration does not fail on existing duplicates** (`UsageMeteringConcurrency`). It first sets blank references to
   NULL. Then it gives every later copy of a `(TenantId, ReferenceId)` (by `OccurredAt`, `Id`) the suffix `#dup-{id}` and
   raises a WARNING with the count. Quantities are untouched: such a copy was counted into its balance, and a period may
   have been billed since, so only an operator can correct it (credit the customer). Without duplicates it changes nothing.

Rejected:

- **Optimistic only** (the xmin token plus retry on `DbUpdateConcurrencyException`). A busy meter is exactly where records
  collide: N concurrent records cost O(N²) attempts and exhaust a bounded retry. The decision would also be made on a stale
  read and then retried, where the lock makes it once.
- **An atomic `UPDATE … SET "UsedQuantity" = "UsedQuantity" + @q RETURNING`.** It fixes the counter but not the decisions
  around it. `CanAccept` (allowance, prepaid credit, hold, overage), the prepaid draw-down and the auto-load trigger would
  have to be re-implemented in SQL beside the domain model, and the close and the consumers would still need a lock.

## Consequences

- Usage counts, overage bills and the prepaid credit are exact under any interleaving of records, closes, sweeps and
  charge outcomes. A record answered 200 is counted exactly once.
- Records of ONE customer and meter are serialized on the row: per-balance throughput is bounded by one short transaction
  (a few ms). Different customers and meters stay parallel.
- A charge-outcome consumer that races records on a busy meter may meet `40001` and be retried (the same as before this
  change: its UPDATE already failed that way). A message that loses five times goes to `_error`, not silently lost.
- `UsageBalance` writes must load, change and save in ONE context inside the lock. A test or tool that saves a stale
  entity now gets `DbUpdateConcurrencyException`.
- The period close and the auto-load sweep commit per balance. A failure part-way leaves the balances before it closed,
  and the job's next run (or its retry) closes the rest.
- Pinned by `UsageMeteringConcurrencyTests`, on real Postgres with the real migrations and the EF bus and consumer outboxes.
  The races are made deterministic: a save gate holds the first writer until Postgres shows the second one waiting on a
  lock. The tests cover:
  - two held records both count, and 25 at once give the exact total;
  - ten first writes create one balance;
  - a reference twice at once counts once, on the same balance and across meters (the index);
  - the cap holds for a racing pair and a burst;
  - the record and close races both ways, and two closes at once;
  - the charge-failed consumer against a record;
  - the migration's dedupe.

  The negative control (lock disabled) fails 9 of the 13 cases. The four that still pass are the reference-index and
  migration cases, which the unique index carries on its own.
