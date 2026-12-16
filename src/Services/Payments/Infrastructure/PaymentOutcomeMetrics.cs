using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// Payment and refund outcomes and the ledger's trial balance (audit C3, ADR-0089), on the <c>3commerce.payments</c>
/// meter (added in Payments' Program.cs) — the "Payment failure rate", "Refund failed" and "Ledger out of balance"
/// alerts.
/// </summary>
public static class PaymentOutcomeMetrics
{
    private static readonly Meter Meter = new(PaymentWebhookMetrics.MeterName);

    private static readonly Counter<long> Payments = Meter.CreateCounter<long>(
        "payments_payment_outcome_total",
        description: "Order payments that reached an outcome at the provider, by outcome: succeeded, failed (declined), voided (cancelled before it settled).");

    private static readonly Counter<long> Refunds = Meter.CreateCounter<long>(
        "payments_refund_outcome_total",
        description: "Refunds executed against the provider, by outcome (completed | failed) and, for failures, reason (no_captured_payment | amount_exceeds_remaining | provider_declined).");

    private static readonly Gauge<long> Imbalance = Meter.CreateGauge<long>(
        "payments_ledger_imbalance_minor",
        description: "Σ debits − Σ credits over every journal line of the currency, in minor units, at the last trial balance. Anything but 0 means the double-entry ledger no longer balances.");

    /// <param name="outcome">succeeded | failed | voided</param>
    public static void RecordPayment(string outcome) =>
        Payments.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordRefundCompleted() =>
        Refunds.Add(1, new KeyValuePair<string, object?>("outcome", "completed"), new KeyValuePair<string, object?>("reason", ""));

    public static void RecordRefundFailed(RefundFailureReason reason) =>
        Refunds.Add(1, new KeyValuePair<string, object?>("outcome", "failed"), new KeyValuePair<string, object?>("reason", ReasonLabel(reason)));

    /// <summary>
    /// The trial balance per currency: Σ debits − Σ credits over every journal line (one aggregate over the
    /// (AccountCode, Currency)-indexed lines). Each entry is balanced by the deferred constraint trigger
    /// (<c>trg_ledger_balance</c>), so a non-zero here means that guarantee was bypassed or broken — a trigger dropped,
    /// a line written outside the domain path, a restore that lost rows. Records the gauge and returns the figures.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, long>> TrialBalanceAsync(PaymentsDbContext db, CancellationToken ct)
    {
        var rows = await db.JournalLines.AsNoTracking()
            .GroupBy(l => l.Currency)
            .Select(g => new { Currency = g.Key, Debits = g.Sum(l => l.DebitMinor), Credits = g.Sum(l => l.CreditMinor) })
            .ToListAsync(ct);
        var balance = rows.ToDictionary(r => r.Currency, r => r.Debits - r.Credits);
        foreach (var (currency, net) in balance)
        {
            Imbalance.Record(net, new KeyValuePair<string, object?>("currency", currency));
        }

        return balance;
    }

    private static string ReasonLabel(RefundFailureReason reason) => reason switch
    {
        RefundFailureReason.NoCapturedPayment => "no_captured_payment",
        RefundFailureReason.AmountExceedsRemaining => "amount_exceeds_remaining",
        RefundFailureReason.ProviderDeclined => "provider_declined",
        RefundFailureReason.PaymentDisputed => "payment_disputed",
        _ => "other",
    };
}
