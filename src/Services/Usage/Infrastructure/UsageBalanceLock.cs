using Microsoft.EntityFrameworkCore;

namespace ThreeCommerce.Usage.Infrastructure;

/// <summary>
/// The pessimistic lock every writer of a usage balance takes on its row BEFORE it reads the balance it decides on (audit E2 /
/// messaging F5, ADR-0095): <c>SELECT … FOR UPDATE</c> on <c>usage."UsageBalances"</c>, held until the caller's transaction ends.
/// <para>
/// A usage record, the hourly period close, the auto-load sweep and Payments' charge outcomes all read-modify-write one row.
/// At READ COMMITTED without a lock the last writer won: two records for one customer and meter counted one, a record
/// overtook the allowance cap, and a record racing the close was lost or billed twice. With the lock they queue on the row and
/// each decides on the committed state of the one before it. Under the consumer outbox's REPEATABLE READ the lock raises
/// <c>40001</c> for a row changed after the snapshot; the message is retried and the retry decides on the new state.
/// </para>
/// <list type="bullet">
/// <item>It must run inside a transaction (the lock is released at its end).</item>
/// <item>Load (or reload) the balance AFTER the lock: under READ COMMITTED only a read after it sees the winner's row.</item>
/// <item>Several rows are locked in <c>Id</c> order, so two writers of the same rows cannot deadlock.</item>
/// <item>A non-relational provider (EF InMemory in unit tests) has no locks: nothing happens.</item>
/// </list>
/// </summary>
public static class UsageBalanceLock
{
    public static Task LockAsync(UsageDbContext db, Guid balanceId, CancellationToken ct) => LockAsync(db, [balanceId], ct);

    public static async Task LockAsync(UsageDbContext db, IReadOnlyCollection<Guid> balanceIds, CancellationToken ct)
    {
        if (balanceIds.Count == 0 || !db.Database.IsRelational())
        {
            return;
        }

        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("A usage balance lock outside a transaction is released at once; open one first.");
        }

        // Schema-qualified raw SQL (ADR-0022); the rows are not returned — the caller loads them through EF afterwards.
        var ids = balanceIds.Distinct().ToArray();
        await db.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM usage.\"UsageBalances\" WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE", ct);
    }
}
