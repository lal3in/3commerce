using Microsoft.EntityFrameworkCore;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// The pessimistic lock a money movement takes on its payment row BEFORE it asks a provider to move money (audit E1 /
/// money F5, ADR-0094): <c>SELECT … FOR UPDATE</c> on <c>payments."Payments"</c>, held until the caller's transaction ends.
/// <para>
/// Two refunds of one payment used to read the same remaining balance, BOTH called the provider, and only then collided on
/// the payment row: the loser rolled back (or, under READ COMMITTED, overwrote <c>RefundedMinor</c>) although its provider
/// refund had already gone out. With the lock the second refund waits for the first to commit and then decides on the
/// committed state: under the consumer outbox's REPEATABLE READ the lock itself raises <c>40001</c> for a row changed
/// after the snapshot, the message is retried, and the retry re-checks the remaining balance before any provider call.
/// </para>
/// <list type="bullet">
/// <item>It must run inside a transaction (the lock is released at its end): the caller opens one when none is open.</item>
/// <item>Load the payment AFTER the lock (or reload it): under READ COMMITTED only a read after the lock sees the
/// winner's committed row.</item>
/// <item>A non-relational provider (EF InMemory in unit tests) has no locks: nothing happens.</item>
/// </list>
/// </summary>
public static class PaymentRowLock
{
    public static async Task LockAsync(PaymentsDbContext db, Guid paymentId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return;
        }

        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("A payment row lock outside a transaction is released at once; open one first.");
        }

        // Schema-qualified raw SQL (ADR-0022); the row is not returned — the caller loads it through EF afterwards.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM payments.\"Payments\" WHERE \"Id\" = {paymentId} FOR UPDATE", ct);
    }
}
