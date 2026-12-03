using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure.Sagas;

namespace ThreeCommerce.Ordering.Infrastructure.Scheduling;

/// <summary>What one expiry sweep did.</summary>
/// <param name="LockAcquired">False when another replica held the sweep lock — this run did nothing.</param>
/// <param name="Expired">Sagas sent their <see cref="CheckoutExpired"/> by this run.</param>
/// <param name="Stuck">AwaitingPayment sagas whose expiry was sent at least <see cref="CheckoutExpirySweeper.StuckGrace"/> ago and that still have not moved.</param>
/// <param name="OrphanAttempts">AwaitingPayment attempts past the window + grace that have no saga at all.</param>
public sealed record CheckoutExpirySweepResult(bool LockAcquired, int Expired, int Stuck, int OrphanAttempts);

/// <summary>
/// The durable checkout timeout (ADR-0073). Every AwaitingPayment saga whose <see cref="CheckoutState.ExpiresAt"/>
/// has passed is sent <see cref="CheckoutExpired"/> through the transactional outbox; the saga then takes its own
/// timeout transition and publishes the same <c>OrderCancelled("checkout timed out")</c> it always did, so the
/// compensation (order + attempt Cancelled, coupon hold released) is identical.
/// <list type="bullet">
/// <item>Restart-proof: the deadline is a column of the saga row, nothing lives in process memory.</item>
/// <item>Replica-safe: the run holds a transaction-scoped Postgres advisory lock; a replica that can't take it skips.</item>
/// <item>Idempotent: a saga is re-sent its expiry only <see cref="ResendAfter"/> after the last send, and a repeated
///   or late expiry for a saga that already finished is discarded by the state machine.</item>
/// </list>
/// It never cancels an attempt that has no saga: that only happens when the saga finished and its follow-up
/// message (perhaps <c>CheckoutCompleted</c> — a PAID order) has not been applied, so those are only counted and
/// logged for an operator (metric <c>ordering_checkout_orphan_attempts</c>).
/// </summary>
public sealed class CheckoutExpirySweeper(
    OrderingDbContext db,
    IPublishEndpoint publisher,
    TimeProvider clock,
    ILogger<CheckoutExpirySweeper> logger)
{
    /// <summary>The saga state name the sweep looks for (MassTransit stores the state's property name).</summary>
    public const string AwaitingPaymentState = "AwaitingPayment";

    /// <summary>How many due sagas one run sends their expiry to (the next run takes the rest).</summary>
    public const int BatchSize = 500;

    /// <summary>A saga still AwaitingPayment this long after its last expiry send is sent it again.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(10);

    /// <summary>An AwaitingPayment saga whose expiry was sent at least this long ago counts as stuck (alertable).</summary>
    public static readonly TimeSpan StuckGrace = TimeSpan.FromMinutes(10);

    public Task<CheckoutExpirySweepResult> SweepAsync(CancellationToken ct) => SweepAsync(clock.GetUtcNow(), ct);

    public async Task<CheckoutExpirySweepResult> SweepAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // One sweeper at a time across replicas: a transaction-scoped lock, released by the commit/rollback below
        // (or by Postgres if this process dies). Advisory locks are per database, so the key only has to be unique
        // within ordering_db (PromotionRedemptionService uses the separate two-key space).
        var locked = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtext('ordering.checkout-expiry')) AS \"Value\"")
            .SingleAsync(ct);
        if (!locked)
        {
            logger.LogDebug("Checkout expiry sweep skipped: another replica holds the sweep lock");
            return new CheckoutExpirySweepResult(false, 0, 0, 0);
        }

        // Stuck = the expiry was sent a while ago and the saga still has not moved (the bus lost it, or it faulted).
        // Counted BEFORE this run re-sends, so a saga merely getting its first expiry now is never "stuck".
        var stuckBefore = now - StuckGrace;
        var stuck = await db.CheckoutStates
            .CountAsync(s => s.CurrentState == AwaitingPaymentState && s.ExpirySweptAt != null && s.ExpirySweptAt <= stuckBefore, ct);

        var resendBefore = now - ResendAfter;
        var due = await db.CheckoutStates
            .Where(s => s.CurrentState == AwaitingPaymentState
                && s.ExpiresAt <= now
                && (s.ExpirySweptAt == null || s.ExpirySweptAt <= resendBefore))
            .OrderBy(s => s.ExpiresAt)
            .Select(s => s.CorrelationId)
            .Take(BatchSize)
            .ToListAsync(ct);

        if (due.Count > 0)
        {
            foreach (var orderId in due)
            {
                await publisher.Publish(new CheckoutExpired(orderId), ct); // staged in the EF outbox
            }

            await db.CheckoutStates
                .Where(s => due.Contains(s.CorrelationId))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.ExpirySweptAt, now), ct);
            await db.SaveChangesAsync(ct); // writes the staged outbox rows in this transaction
        }

        var orphanBefore = now - CheckoutStateMachine.PaymentWindow - StuckGrace;
        var orphans = await db.CheckoutAttempts
            .CountAsync(a => a.Status == CheckoutAttemptStatus.AwaitingPayment
                && a.CreatedAt <= orphanBefore
                && !db.CheckoutStates.Any(s => s.CorrelationId == a.Id), ct);

        await tx.CommitAsync(ct);

        CheckoutExpiryMetrics.RecordSweep(due.Count, stuck, orphans);
        if (due.Count > 0)
        {
            logger.LogInformation(
                "Checkout expiry sweep timed out {ExpiredCount} checkout saga(s) past their payment window: {OrderIds}",
                due.Count, string.Join(',', due.Take(20)));
        }

        if (stuck > 0)
        {
            logger.LogWarning(
                "Checkout expiry sweep: {StuckCount} checkout saga(s) stuck in AwaitingPayment — expiry sent {GraceMinutes}+ min ago, saga did not move (re-sent; check the Ordering bus and error queues)",
                stuck, StuckGrace.TotalMinutes);
        }

        if (orphans > 0)
        {
            logger.LogWarning(
                "Checkout expiry sweep: {OrphanCount} checkout attempt(s) stuck in AwaitingPayment with no saga (left for an operator — never auto-cancelled)",
                orphans);
        }

        return new CheckoutExpirySweepResult(true, due.Count, stuck, orphans);
    }
}
