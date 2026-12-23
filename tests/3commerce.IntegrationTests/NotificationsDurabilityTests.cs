using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Workers.Notifications.Consumers;
using ThreeCommerce.Workers.Notifications.Domain;
using ThreeCommerce.Workers.Notifications.Email;
using ThreeCommerce.Workers.Notifications.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit E9 (messaging F9/F10, ADR-0102) on real Postgres with the real migrations: the Notifications worker's emails
/// survive a restart and a broker redelivery.
/// <list type="bullet">
/// <item>The order→email map is durable: a "restarted" worker (fresh scope, fresh consumer) still sends tracking to the shopper.</item>
/// <item>An order whose email is unknown sends nothing, records a Failed delivery, and never uses a placeholder address.</item>
/// <item>The same message delivered twice sends one email (consumer inbox).</item>
/// <item>Retention purges old order→email rows.</item>
/// </list>
/// </summary>
[Trait("Category", "Integration")]
public sealed class NotificationsDurabilityTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18").Build();
    private readonly EmailCollector _sender = new();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await using var db = NewContext();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    private NotificationsDbContext NewContext() => new(new DbContextOptionsBuilder<NotificationsDbContext>()
        .UseNpgsql(_postgres.GetConnectionString(), o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")).Options);

    private ServiceProvider NewWorker(Action<IBusRegistrationConfigurator>? configure = null)
    {
        // Each call is one worker process: nothing is shared with the previous one except the database.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new EmailTemplates("https://shop.example"));
        services.AddSingleton<IEmailSender>(_sender);
        services.AddSingleton<DeliveryLog>();
        services.AddScoped<IOrderEmailLookup, EfOrderEmailLookup>();
        services.AddDbContext<NotificationsDbContext>(o => o.UseNpgsql(_postgres.GetConnectionString(),
            n => n.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
        services.AddMassTransitTestHarness(bus =>
        {
            bus.AddEntityFrameworkOutbox<NotificationsDbContext>(outbox =>
            {
                outbox.UsePostgres();
                outbox.LockStatementProvider = new MassTransit.EntityFrameworkCoreIntegration.PostgresLockStatementProvider(enableSchemaCaching: false);
            });
            bus.AddConfigureEndpointsCallback((ctx, _, cfg) => cfg.UseEntityFrameworkOutbox<NotificationsDbContext>(ctx));
            bus.AddConsumer<OrderConfirmedConsumer>();
            bus.AddConsumer<TrackingAssignedConsumer>();
            configure?.Invoke(bus);
        });
        return services.BuildServiceProvider(true);
    }

    private static OrderConfirmed Order(Guid orderId, string email) => new(
        orderId, Guid.CreateVersion7(), email, 1190, "AUD", new ShipToInfo("Sam", "1 Road", "Sydney", "2000", "AU"), []);

    private static async Task WaitAsync(Func<Task<bool>> done)
    {
        for (var i = 0; i < 100 && !await done(); i++)
        {
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Tracking_email_still_reaches_the_shopper_after_the_worker_restarts()
    {
        var orderId = Guid.CreateVersion7();
        // The first process saw OrderConfirmed (what OrderConfirmedConsumer does), then died.
        await using (var first = new ServiceCollection().AddSingleton(TimeProvider.System)
            .AddDbContext<NotificationsDbContext>(o => o.UseNpgsql(_postgres.GetConnectionString(),
                n => n.MigrationsHistoryTable("__EFMigrationsHistory", "public")))
            .AddScoped<IOrderEmailLookup, EfOrderEmailLookup>().BuildServiceProvider(true))
        {
            await using var scope = first.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IOrderEmailLookup>().RememberAsync(orderId, "shopper@example.com");
        }

        // A brand-new process: no in-memory state survives.
        await using var second = NewWorker();
        var restarted = second.GetRequiredService<ITestHarness>();
        await restarted.Start();
        await restarted.Bus.Publish(new TrackingAssigned(Guid.CreateVersion7(), orderId, "AusPost", "TRK123"));
        await WaitAsync(() => Task.FromResult(_sender.Sent.Count == 1));

        var sent = Assert.Single(_sender.Sent);
        Assert.Equal("shopper@example.com", sent.To);
        Assert.DoesNotContain("3commerce.local", sent.To, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tracking_for_an_order_with_no_known_email_records_a_failed_delivery_and_sends_nothing()
    {
        var orderId = Guid.CreateVersion7();
        await using var worker = NewWorker();
        var harness = worker.GetRequiredService<ITestHarness>();
        await harness.Start();
        await harness.Bus.Publish(new TrackingAssigned(Guid.CreateVersion7(), orderId, "AusPost", "TRK404"));
        var reference = $"tracking-assigned:{orderId:D}";
        await WaitAsync(async () =>
        {
            await using var db = NewContext();
            return await db.Deliveries.AnyAsync(d => d.Reference == reference);
        });

        Assert.Empty(_sender.Sent);
        await using var check = NewContext();
        var row = await check.Deliveries.SingleAsync(d => d.Reference == reference);
        Assert.Equal(NotificationStatus.Failed, row.Status);
        Assert.DoesNotContain("3commerce.local", row.Recipient, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_message_delivered_twice_sends_one_email()
    {
        var orderId = Guid.CreateVersion7();
        var messageId = Guid.NewGuid();
        await using var worker = NewWorker();
        var harness = worker.GetRequiredService<ITestHarness>();
        await harness.Start();

        await harness.Bus.Publish(Order(orderId, "once@example.com"), c => c.MessageId = messageId);
        await WaitAsync(() => Task.FromResult(_sender.Sent.Count == 1));
        await harness.Bus.Publish(Order(orderId, "once@example.com"), c => c.MessageId = messageId); // broker redelivery
        await Task.Delay(1500);

        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Retention_purges_old_order_emails_only()
    {
        var oldId = Guid.CreateVersion7();
        var freshId = Guid.CreateVersion7();
        await using (var db = NewContext())
        {
            db.OrderEmails.Add(new OrderEmail { OrderId = oldId, Email = "old@example.com", RecordedAt = DateTimeOffset.UtcNow.AddDays(-400) });
            db.OrderEmails.Add(new OrderEmail { OrderId = freshId, Email = "new@example.com", RecordedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await using var sp = NewWorker();
        var purge = new OrderEmailRetentionService(sp.GetRequiredService<IServiceScopeFactory>(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), TimeProvider.System, NullLogger<OrderEmailRetentionService>.Instance);
        await purge.PurgeAsync(default);

        await using var check = NewContext();
        Assert.False(await check.OrderEmails.AnyAsync(x => x.OrderId == oldId));
        Assert.True(await check.OrderEmails.AnyAsync(x => x.OrderId == freshId));
    }

    private sealed class EmailCollector : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            lock (Sent)
            {
                Sent.Add(message);
            }

            return Task.CompletedTask;
        }
    }
}
