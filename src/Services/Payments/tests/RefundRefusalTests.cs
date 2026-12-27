using MassTransit;
using MassTransit.Testing;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Payments.Api.Endpoints;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// Audit E1 / money F2 (ADR-0094): a disputed or charged-back payment is not refundable — the dispute already reversed what
/// was still standing WITHOUT counting it in <c>RefundedMinor</c>, so a refund would hand the same gross back a second
/// time — and a voided payment was never captured. The one refund path refuses all three with a reason the operator sees
/// (the RMA queue shows <see cref="RefundFailed.Detail"/>); a won dispute makes the payment refundable again. Plus the
/// webhook-side race classification and its 409 answer (the concurrency itself is pinned on Postgres by
/// <c>PaymentsConcurrencyTests</c>).
/// </summary>
public class RefundRefusalTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_disputed_payment_is_refused_without_reaching_the_provider()
    {
        var (name, orderId, rail) = await CapturedAsync("pi_disputed");
        await WebhookAsync(name, rail, "evt_dp_1", PaymentWebhookKind.DisputeCreated, "pi_disputed");

        var (completed, failed) = await RefundAsync(name, rail, new RefundRequested(Guid.CreateVersion7(), orderId, 1_000, "goodwill", "admin"));

        Assert.Null(completed);
        Assert.Equal(RefundFailureReason.PaymentDisputed, failed!.Reason);
        Assert.Contains("under dispute", failed.Detail);
        Assert.Empty(rail.Refunds);
        await using var db = NewDb(name);
        var payment = await db.Payments.SingleAsync(p => p.OrderId == orderId);
        Assert.Equal((PaymentStatus.Disputed, 0L), (payment.Status, payment.RefundedMinor));
        Assert.Empty(await db.Refunds.ToListAsync());
        // Sale + chargeback only: no refund reversal on top of the dispute reversal.
        Assert.Equal(2, await db.JournalEntries.CountAsync());
        await AssertBalancedAsync(db);
    }

    [Fact]
    public async Task A_charged_back_payment_is_refused_with_the_chargeback_reason()
    {
        var (name, orderId, rail) = await CapturedAsync("pi_lost");
        await WebhookAsync(name, rail, "evt_lost_1", PaymentWebhookKind.DisputeClosedLost, "pi_lost");

        var (completed, failed) = await RefundAsync(name, rail, new RefundRequested(Guid.CreateVersion7(), orderId, 5_000, "full", "support"));

        Assert.Null(completed);
        Assert.Equal(RefundFailureReason.PaymentDisputed, failed!.Reason);
        Assert.Contains("charged back", failed.Detail);
        Assert.Empty(rail.Refunds);
        await using var db = NewDb(name);
        Assert.Equal(PaymentStatus.Chargeback, (await db.Payments.SingleAsync(p => p.OrderId == orderId)).Status);
        await AssertBalancedAsync(db);
    }

    [Fact]
    public async Task A_voided_payment_has_nothing_captured_to_refund()
    {
        var name = Db();
        var orderId = Guid.CreateVersion7();
        await AddPaymentAsync(name, orderId, "pi_voided", PaymentStatus.Voided);
        var rail = new RecordingProvider();

        var (completed, failed) = await RefundAsync(name, rail, new RefundRequested(Guid.CreateVersion7(), orderId, 1_000, "x", "admin"));

        Assert.Null(completed);
        Assert.Equal(RefundFailureReason.NoCapturedPayment, failed!.Reason);
        Assert.Contains("voided", failed.Detail);
        Assert.Empty(rail.Refunds);
    }

    [Fact]
    public async Task A_won_dispute_makes_the_payment_refundable_again()
    {
        var (name, orderId, rail) = await CapturedAsync("pi_won");
        await WebhookAsync(name, rail, "evt_won_1", PaymentWebhookKind.DisputeCreated, "pi_won");
        await WebhookAsync(name, rail, "evt_won_2", PaymentWebhookKind.DisputeClosedWon, "pi_won");

        var (completed, failed) = await RefundAsync(name, rail, new RefundRequested(Guid.CreateVersion7(), orderId, 1_000, "after won", "admin"));

        Assert.Null(failed);
        Assert.Equal(1_000, completed!.AmountMinor);
        Assert.Single(rail.Refunds);
        await using var db = NewDb(name);
        var payment = await db.Payments.SingleAsync(p => p.OrderId == orderId);
        Assert.Equal((PaymentStatus.Succeeded, 1_000L), (payment.Status, payment.RefundedMinor));
        await AssertBalancedAsync(db);
    }

    [Fact]
    public void A_concurrency_failure_or_a_duplicate_dispute_reference_is_a_lost_race_and_other_conflicts_are_not()
    {
        Assert.True(PaymentEventProcessor.IsLostRace(new DbUpdateConcurrencyException("status changed")));
        Assert.True(PaymentEventProcessor.IsLostRace(new DbUpdateException("dup", Unique(PaymentsDbContext.DisputeReferenceIndex))));
        Assert.False(PaymentEventProcessor.IsLostRace(new DbUpdateException("dup", Unique("PK_WebhookInbox"))));
        Assert.False(PaymentEventProcessor.IsLostRace(new DbUpdateException("other")));
    }

    [Fact]
    public void A_lost_race_is_answered_409_so_the_provider_redelivers_it()
    {
        var ev = new PaymentWebhookEvent("evt_race", PaymentWebhookKind.DisputeFundsWithdrawn, "pi_race", 0, 0, null);

        var problem = Assert.IsType<ProblemHttpResult>(WebhookEndpoints.Answer(WebhookOutcome.Conflicted, ev).Result);

        Assert.Equal(409, problem.StatusCode);
        Assert.Contains("evt_race", problem.ProblemDetails.Detail);
    }

    private static PostgresException Unique(string constraint) =>
        new("duplicate key value violates unique constraint", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: constraint);

    // ---- harness (EF InMemory; the real processor and the real refund consumer on the MassTransit test harness) ----

    private static string Db() => $"refusal_{Guid.NewGuid():N}";

    private static PaymentsDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(name).Options);

    private static PaymentModeResolver Modes() =>
        new(PaymentTestSupport.Config(("Payments:Mode", "Sandbox")), PaymentTestSupport.Env(Environments.Development));

    private static PaymentEventProcessor Processor(PaymentsDbContext db, RecordingProvider rail) =>
        new(db, new RecordingPublisher(), new NoDedupe(), new FixedTime(Now), new ListLogger<PaymentEventProcessor>(),
            new SubscriptionService(db, new SingleProviderRegistry(rail), Modes(), new FixedTime(Now), new ListLogger<SubscriptionService>(), new RecordingPublisher(), new RecordingAudit()),
            UsageBilling.For(db, rail, new FixedTime(Now)), CancelledOrders.For(db));

    private static async Task WebhookAsync(string name, RecordingProvider rail, string eventId, PaymentWebhookKind kind, string intent)
    {
        await using var db = NewDb(name);
        var outcome = await Processor(db, rail).ProcessAsync(
            new PaymentWebhookEvent(eventId, kind, intent, 0, 0, null, ProviderDisputeId: kind >= PaymentWebhookKind.DisputeCreated ? "dp_1" : null), default);
        Assert.Equal(WebhookOutcome.Processed, outcome);
    }

    /// <summary>A captured 5 000 EUR payment (no storefront: the shared accounts), booked by its success webhook.</summary>
    private static async Task<(string Name, Guid OrderId, RecordingProvider Rail)> CapturedAsync(string intent)
    {
        var name = Db();
        var orderId = Guid.CreateVersion7();
        await AddPaymentAsync(name, orderId, intent, PaymentStatus.Pending);
        var rail = new RecordingProvider();
        await WebhookAsync(name, rail, $"evt_{intent}", PaymentWebhookKind.PaymentSucceeded, intent);
        return (name, orderId, rail);
    }

    private static async Task AddPaymentAsync(string name, Guid orderId, string intent, PaymentStatus status)
    {
        await using var db = NewDb(name);
        db.Payments.Add(new Payment
        {
            Id = Guid.CreateVersion7(),
            TenantId = Guid.Parse("0196f000-0000-7000-8000-00000000e1e1"),
            OrderId = orderId,
            PaymentIntentId = intent,
            AmountMinor = 5_000,
            TaxMinor = 455,
            Currency = "EUR",
            Status = status,
            CreatedAt = Now,
        });
        await db.SaveChangesAsync();
    }

    private static async Task AssertBalancedAsync(PaymentsDbContext db)
    {
        var entries = await db.JournalEntries.Include(e => e.Lines).ToListAsync();
        Assert.All(entries, e => Assert.Equal(e.Lines.Sum(l => l.DebitMinor), e.Lines.Sum(l => l.CreditMinor)));
    }

    private static async Task<(RefundCompleted? Completed, RefundFailed? Failed)> RefundAsync(string name, RecordingProvider rail, RefundRequested request)
    {
        await using var services = new ServiceCollection()
            .AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase(name))
            .AddSingleton<IPaymentProviderRegistry>(new SingleProviderRegistry(rail))
            .AddSingleton(Modes())
            .AddSingleton<TimeProvider>(new FixedTime(Now.AddDays(1)))
            .AddLogging()
            .AddMassTransitTestHarness(x => x.AddConsumer<ExecuteRefundConsumer>())
            .BuildServiceProvider(true);
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(request);
            Assert.True(await harness.Consumed.Any<RefundRequested>(x => x.Context.Message.RefundId == request.RefundId));
            Assert.Null((await harness.Consumed.SelectAsync<RefundRequested>(x => x.Context.Message.RefundId == request.RefundId).First()).Exception);
            return ((await harness.Published.SelectAsync<RefundCompleted>(x => x.Context.Message.RefundId == request.RefundId).FirstOrDefault())?.Context.Message,
                (await harness.Published.SelectAsync<RefundFailed>(x => x.Context.Message.RefundId == request.RefundId).FirstOrDefault())?.Context.Message);
        }
        finally
        {
            await harness.Stop();
        }
    }
}
