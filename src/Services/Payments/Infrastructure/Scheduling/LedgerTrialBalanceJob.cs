using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;

namespace ThreeCommerce.Payments.Infrastructure.Scheduling;

/// <summary>
/// Runs the ledger's trial balance every 5 minutes and publishes it as <c>payments_ledger_imbalance_minor{currency}</c>
/// (audit C3, ADR-0089) — the "Ledger out of balance" alert. Read-only; appears in the Scheduled-Job Manager. Gated by
/// Scheduling:Enabled.
/// </summary>
public sealed class LedgerTrialBalanceJob(PaymentsDbContext db) : IScheduledJob
{
    public const string JobName = "ledger-trial-balance";
    public const string Cron = "0 0/5 * * * ?";

    public string Name => JobName;

    public string CronSchedule => Cron;

    public Task ExecuteAsync(CancellationToken ct) => PaymentOutcomeMetrics.TrialBalanceAsync(db, ct);
}
