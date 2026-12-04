using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;

namespace ThreeCommerce.Fulfillment.Infrastructure.Scheduling;

/// <summary>
/// Every minute, give back the checkout stock holds whose window has lapsed (ADR-0078, <see cref="StockReservationExpirySweeper"/>).
/// Appears in the Scheduled-Job Manager. Gated by Scheduling:Enabled (off in the integration tests, which boot many hosts
/// in one process and call the sweeper directly).
/// </summary>
public sealed class StockReservationExpiryJob(StockReservationExpirySweeper sweeper) : IScheduledJob
{
    public const string JobName = "stock-reservation-expiry";
    public const string Cron = "30 * * * * ?";

    public string Name => JobName;

    public string CronSchedule => Cron;

    public Task ExecuteAsync(CancellationToken ct) => sweeper.SweepAsync(ct);
}
