using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;

namespace ThreeCommerce.Ordering.Infrastructure.Scheduling;

/// <summary>
/// Fires the durable checkout timeout (ADR-0073) every minute: <see cref="CheckoutExpirySweeper"/> cancels every
/// checkout whose payment window has run out, so a timed-out checkout is cancelled within a minute of its deadline
/// whatever restarted in between. Appears in the Scheduled-Job Manager. Gated by Scheduling:Enabled (off in the
/// integration tests, which boot many hosts in one process and call the sweeper directly).
/// </summary>
public sealed class CheckoutExpiryJob(CheckoutExpirySweeper sweeper) : IScheduledJob
{
    public const string JobName = "checkout-expiry";
    public const string Cron = "0 * * * * ?";

    public string Name => JobName;

    public string CronSchedule => Cron;

    public Task ExecuteAsync(CancellationToken ct) => sweeper.SweepAsync(ct);
}
