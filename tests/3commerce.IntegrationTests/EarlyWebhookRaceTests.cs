using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Redis;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// audit A5 / messaging F3 (ADR-0075): the provider's success webhook lands WHILE the authorization is still running — a
/// saved card is charged synchronously by the provider call, and the provider may notify before that call even returns.
/// The REAL <see cref="AuthorizePaymentConsumer"/> runs inside MassTransit's EF consumer outbox transaction on real
/// Postgres (as in production); a provider double delivers the webhook through the REAL
/// <see cref="PaymentEventProcessor"/> from inside its authorize call, on a connection of its own. Before the fix the
/// Payment row only committed with the consumer's outbox, so the webhook found nothing, was recorded as processed and
/// was lost: the payment stayed Pending and the order was cancelled with the card charged.
/// </summary>
[Trait("Category", "Integration")]
public class EarlyWebhookRaceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18").WithCommand("-c", "max_connections=200").Build();
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _connectionString = _postgres.GetConnectionString();
        await using var db = NewContext();
        await db.Database.MigrateAsync(); // the real migrations
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    [Fact]
    public async Task A_success_webhook_landing_mid_authorization_is_deferred_then_booked_once_on_redelivery()
    {
        var orderId = Guid.CreateVersion7();
        var ev = new PaymentWebhookEvent($"evt_race_{orderId:N}", PaymentWebhookKind.PaymentSucceeded, $"pi_race_{orderId:N}", 5_000, 0, null);

        await using var run = await StartAsync(ev);
        var result = await run.AuthorizeAsync(orderId);

        // During the provider call: the Payment row was already committed (Pending, no intent yet) — outside the consumer's
        // still-open outbox transaction — and the webhook was NOT recorded as processed, so the provider will redeliver it.
        Assert.Equal<(PaymentStatus, string)?>((PaymentStatus.Pending, string.Empty), run.SeenDuringCall);
        Assert.Equal(WebhookOutcome.Deferred, run.MidCallOutcome);
        Assert.Equal(ev.PaymentIntentId, result.PaymentIntentId);
        await using (var db = NewContext())
        {
            Assert.False(await db.WebhookInbox.AnyAsync(x => x.EventId == ev.EventId));
            Assert.Equal(1, (await db.UnmatchedWebhookEvents.SingleAsync(u => u.EventId == ev.EventId)).Attempts);
        }

        // The provider redelivers: booked now.
        Assert.Equal(WebhookOutcome.Processed, await run.DeliverAsync(ev));
        // …and a duplicate delivery changes nothing.
        Assert.Equal(WebhookOutcome.Duplicate, await run.DeliverAsync(ev));

        await AssertBookedOnceAsync(run, orderId, ev);
    }

    [Fact]
    public async Task A_webhook_carrying_its_order_is_booked_on_its_first_delivery_even_mid_authorization()
    {
        // Stripe echoes metadata.order_id: the webhook attaches the intent to the order's waiting payment itself.
        var orderId = Guid.CreateVersion7();
        var ev = new PaymentWebhookEvent($"evt_meta_{orderId:N}", PaymentWebhookKind.PaymentSucceeded, $"pi_race_{orderId:N}", 5_000, 0, null, OrderId: orderId);

        await using var run = await StartAsync(ev);
        var result = await run.AuthorizeAsync(orderId);

        Assert.Equal(WebhookOutcome.Processed, run.MidCallOutcome);
        Assert.Equal(ev.PaymentIntentId, result.PaymentIntentId); // the consumer's own write found the same intent already there
        Assert.Equal(WebhookOutcome.Duplicate, await run.DeliverAsync(ev));

        await AssertBookedOnceAsync(run, orderId, ev);
    }

    private async Task AssertBookedOnceAsync(Run run, Guid orderId, PaymentWebhookEvent ev)
    {
        await using var db = NewContext();
        var payment = await db.Payments.AsNoTracking().SingleAsync(p => p.OrderId == orderId);
        Assert.Equal((ev.PaymentIntentId, PaymentStatus.Succeeded), (payment.PaymentIntentId, payment.Status));
        Assert.Equal(1, await db.JournalEntries.CountAsync(e => e.Reference == orderId.ToString()));
        Assert.True(await db.WebhookInbox.AnyAsync(x => x.EventId == ev.EventId));
        Assert.False(await db.UnmatchedWebhookEvents.AnyAsync(u => u.EventId == ev.EventId));
        Assert.True(await run.Harness.Published.Any<PaymentSucceeded>(x => x.Context.Message.OrderId == orderId));
        Assert.Single((await run.Harness.Published.SelectAsync<PaymentSucceeded>(x => x.Context.Message.OrderId == orderId).ToListAsync()));
    }

    private PaymentsDbContext NewContext() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseNpgsql(_connectionString).Options);

    private async Task<Run> StartAsync(PaymentWebhookEvent webhook)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Payments:Mode"] = "Sandbox",
            ["Tenancy:DefaultTenantId"] = "00000000-0000-0000-0000-000000000001",
        }).Build();
        var modes = new PaymentModeResolver(config, new DevEnvironment());
        var rail = new RacingRail(webhook.PaymentIntentId);
        var services = new ServiceCollection()
            .AddDbContext<PaymentsDbContext>(o => o.UseNpgsql(_connectionString))
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(modes)
            .AddSingleton<IPaymentProviderRegistry>(new PaymentProviderRegistry([rail], modes))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IDedupeStore, NoDedupe>()
            .AddScoped<SubscriptionService>()
            .AddScoped<UsageChargeBilling>()
            .AddScoped<CancelledOrderPayments>()
            .AddAuditRecorder("payments")
            .AddScoped<PaymentEventProcessor>()
            .AddLogging()
            .AddMassTransitTestHarness(x =>
            {
                x.AddEntityFrameworkOutbox<PaymentsDbContext>(o =>
                {
                    o.UsePostgres();
                    o.LockStatementProvider = new PostgresLockStatementProvider(enableSchemaCaching: false);
                });
                x.AddConfigureEndpointsCallback((context, _, cfg) => cfg.UseEntityFrameworkOutbox<PaymentsDbContext>(context));
                x.AddConsumer<AuthorizePaymentConsumer>();
            })
            .BuildServiceProvider(true);
        var run = new Run(services, rail, webhook, NewContext);
        rail.DuringAuthorize = run.DuringAuthorizeAsync;
        await run.Harness.Start();
        return run;
    }

    private sealed class Run(ServiceProvider services, RacingRail rail, PaymentWebhookEvent webhook, Func<PaymentsDbContext> newContext) : IAsyncDisposable
    {
        public ITestHarness Harness { get; } = services.GetRequiredService<ITestHarness>();
        public (PaymentStatus, string)? SeenDuringCall { get; private set; }
        public WebhookOutcome? MidCallOutcome { get; private set; }

        public async Task<AuthorizePaymentResult> AuthorizeAsync(Guid orderId)
        {
            var response = await Harness.GetRequestClient<AuthorizePayment>().GetResponse<AuthorizePaymentResult>(
                new AuthorizePayment(orderId, 5_000, "EUR", orderId.ToString(), TaxMinor: 400, PaymentOption: "CreditCard"));
            Assert.Equal(1, rail.Calls);
            return response.Message;
        }

        /// <summary>One provider delivery of the webhook, as the endpoint does it: its own scope, its own connection.</summary>
        public async Task<WebhookOutcome> DeliverAsync(PaymentWebhookEvent ev)
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<PaymentEventProcessor>().ProcessAsync(ev, default);
        }

        /// <summary>Inside the provider call (the card is charged): look at what a concurrent reader sees, then deliver.</summary>
        public async Task DuringAuthorizeAsync(Guid orderId)
        {
            await using (var probe = newContext())
            {
                var row = await probe.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.OrderId == orderId);
                SeenDuringCall = row is null ? null : (row.Status, row.PaymentIntentId);
            }

            MidCallOutcome = await DeliverAsync(webhook);
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.Stop();
            await services.DisposeAsync();
        }
    }

    /// <summary>A card rail whose authorize charges synchronously and lets the success webhook race its answer.</summary>
    private sealed class RacingRail(string intentId) : IPaymentProvider
    {
        public Func<Guid, Task>? DuringAuthorize { get; set; }
        public int Calls { get; private set; }
        public string ProviderKey => "stripe";

        public async Task<PaymentResponse> AuthorizeAsync(PaymentRequest request, CancellationToken ct)
        {
            Calls++;
            if (DuringAuthorize is { } during)
            {
                await during(request.OrderId);
            }

            return new PaymentResponse(intentId, $"{intentId}_secret", PaymentOutcome.Succeeded);
        }

        public Task<string> CreateCustomerAsync(Guid userId, string email, CancellationToken ct) => throw new NotSupportedException();
        public Task<SetupIntentResult> CreateSetupIntentAsync(string providerCustomerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SavedPaymentMethodDetails> GetPaymentMethodAsync(string providerPaymentMethodId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProviderRefundResult> RefundAsync(string paymentIntentId, long amountMinor, string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProviderCancelResult> CancelAsync(string paymentIntentId, string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();
        public PaymentWebhookEvent? ParseWebhook(string payload, string signatureHeader, IReadOnlyList<string> secrets) => null;
    }

    /// <summary>No Redis fast-path: the Postgres WebhookInbox is the exactly-once guarantee under test.</summary>
    private sealed class NoDedupe : IDedupeStore
    {
        public Task<bool> IsProcessedAsync(string key, CancellationToken ct) => Task.FromResult(false);
        public Task MarkProcessedAsync(string key, TimeSpan ttl, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class DevEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
