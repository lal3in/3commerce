using Microsoft.EntityFrameworkCore;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// One operator charge of a subscription at a time (audit E3 / money F13): a Postgres SESSION advisory lock on the
/// subscription, taken with <c>pg_try_advisory_lock</c> on the request's own connection and held across the renewal's
/// several commits (the attempt is committed before the provider call, its outcome after it), so a transaction-scoped lock
/// would not span it. A second Renew of the same subscription while one is running — a double click, two operators —
/// does not wait: it is refused (<c>409 renewal_in_progress</c>) before anything is charged.
/// <para>
/// The connection is opened explicitly so EF keeps it for the whole request; the lock is released on dispose (and Npgsql's
/// reset on return to the pool releases a session lock anyway). A non-relational provider (EF InMemory in unit tests)
/// has no locks: the handle is always granted.
/// </para>
/// </summary>
public sealed class SubscriptionChargeLock : IAsyncDisposable
{
    private readonly PaymentsDbContext? _db;
    private readonly string? _key;

    private SubscriptionChargeLock(PaymentsDbContext? db, string? key)
    {
        _db = db;
        _key = key;
    }

    /// <summary>The lock, or null when another request holds it.</summary>
    public static async Task<SubscriptionChargeLock?> TryAcquireAsync(PaymentsDbContext db, Guid subscriptionId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return new SubscriptionChargeLock(null, null);
        }

        var key = subscriptionId.ToString();
        await db.Database.OpenConnectionAsync(ct);
        var acquired = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtext('payments.subscription-charge'), hashtext({key})) AS \"Value\"")
            .SingleAsync(ct);
        if (acquired)
        {
            return new SubscriptionChargeLock(db, key);
        }

        await db.Database.CloseConnectionAsync();
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is null || _key is null)
        {
            return;
        }

        try
        {
            await _db.Database
                .SqlQuery<bool>($"SELECT pg_advisory_unlock(hashtext('payments.subscription-charge'), hashtext({_key})) AS \"Value\"")
                .SingleAsync();
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }
}
