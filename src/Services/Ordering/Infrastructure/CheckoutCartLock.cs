using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ThreeCommerce.Ordering.Infrastructure;

/// <summary>
/// One checkout of a cart at a time (ADR-0074, audit money F23). A Postgres SESSION advisory lock keyed by the cart's
/// owner (the member, or the guest's cart cookie), held on the request's own connection from reading the cart until the
/// checkout attempt is committed — and released BEFORE Payments is asked to authorize, so it never spans a PSP call.
/// A concurrent second submit therefore reads the cart only after the first has recorded its attempt and cleared the
/// cart: with the same <c>Idempotency-Key</c> it finds that attempt and re-attaches, without one it finds an empty cart.
/// <para>
/// A session lock (not a transaction lock) because the coupon reservation inside the section runs its own transaction.
/// It is released explicitly (<see cref="ReleaseAsync"/>, also on dispose); should the release ever fail the connection is
/// closed with it, and Npgsql's reset of a pooled connection (<c>DISCARD ALL</c>) or the server's end of the session
/// drops it. Advisory locks are per database; this one uses the two-key space with its own first key.
/// </para>
/// </summary>
public sealed class CheckoutCartLock : IAsyncDisposable
{
    private readonly OrderingDbContext _db;
    private readonly string _owner;
    private bool _released;

    private CheckoutCartLock(OrderingDbContext db, string owner)
    {
        _db = db;
        _owner = owner;
    }

    /// <summary>The lock owner of a cart: the member's id, else the guest's cart cookie.</summary>
    public static string OwnerOf(Guid? userId, string? cartKey) =>
        userId is { } uid ? $"user:{uid}" : $"cart:{cartKey}";

    /// <summary>Waits for, then takes, the checkout lock of <paramref name="owner"/>'s cart.</summary>
    public static async Task<CheckoutCartLock> AcquireAsync(OrderingDbContext db, string owner, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_lock(hashtext('ordering.checkout-cart'), hashtext({owner}))", ct);
        }
        catch
        {
            await db.Database.CloseConnectionAsync();
            throw;
        }

        return new CheckoutCartLock(db, owner);
    }

    /// <summary>Releases the lock (idempotent). Never cancelled: an abandoned request must still give the lock back.</summary>
    public async ValueTask ReleaseAsync()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        try
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_unlock(hashtext('ordering.checkout-cart'), hashtext({_owner}))", CancellationToken.None);
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    public ValueTask DisposeAsync() => ReleaseAsync();

    /// <summary>
    /// Whether a failed attempt commit means the cart was taken from under the request (its lines already deleted — a
    /// concurrency conflict — or the attempt's (cart, key) already recorded — a unique violation): nothing of this
    /// request was committed, and the caller answers from whichever checkout won.
    /// </summary>
    public static bool IsCartTakenConflict(DbUpdateException ex) =>
        ex is DbUpdateConcurrencyException
        || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
