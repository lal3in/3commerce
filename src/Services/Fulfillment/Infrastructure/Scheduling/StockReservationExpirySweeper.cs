using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ThreeCommerce.Fulfillment.Infrastructure.Scheduling;

/// <summary>What one sweep did. <c>LockAcquired</c> false = another replica was sweeping; this run did nothing.</summary>
public sealed record StockReservationSweepResult(bool LockAcquired, IReadOnlyList<Guid> ExpiredOrderIds);

/// <summary>
/// Gives back checkout stock holds that outlived their window (ADR-0078): normally a checkout's hold ends with its order
/// (confirmed, or <c>OrderCancelled</c> when the payment window runs out), but a hold whose checkout never got recorded
/// (Fulfillment answered after checkout timed out, a crash between reserving and committing) has nobody to cancel it.
/// The hold's <c>ExpiresAt</c> (the payment window + a grace, set by checkout) bounds it.
/// <list type="bullet">
/// <item>Replica-safe: a transaction-scoped Postgres advisory lock; a replica that can't take it skips the run.</item>
/// <item>REPEATABLE READ, like the consumers, so a hold being confirmed or released concurrently fails the run (retried
///   next minute) instead of being given back twice; the reservation's Status is a concurrency token as well.</item>
/// <item>A paid order's hold has no expiry and is never swept.</item>
/// </list>
/// </summary>
public sealed class StockReservationExpirySweeper(
    FulfillmentDbContext db,
    ReservationService reservations,
    TimeProvider clock,
    ILogger<StockReservationExpirySweeper> logger)
{
    /// <summary>How many lapsed holds one run gives back (the next run takes the rest).</summary>
    public const int BatchSize = 200;

    public Task<StockReservationSweepResult> SweepAsync(CancellationToken ct) => SweepAsync(clock.GetUtcNow(), ct);

    public async Task<StockReservationSweepResult> SweepAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var locked = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtext('fulfillment.stock-reservation-expiry')) AS \"Value\"")
            .SingleAsync(ct);
        if (!locked)
        {
            logger.LogDebug("Stock reservation expiry sweep skipped: another replica holds the sweep lock");
            return new StockReservationSweepResult(false, []);
        }

        var expired = await reservations.ExpireDueAsync(now, BatchSize, ct);
        await tx.CommitAsync(ct);
        if (expired.Count > 0)
        {
            logger.LogInformation(
                "Stock reservation expiry sweep gave back {Count} lapsed checkout hold(s): {OrderIds}",
                expired.Count, string.Join(',', expired.Take(20)));
        }

        return new StockReservationSweepResult(true, expired);
    }
}
