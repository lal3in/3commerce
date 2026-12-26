using System.Collections.Concurrent;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Identity;
using ThreeCommerce.BuildingBlocks.Contracts.Ping;
using ThreeCommerce.BuildingBlocks.Contracts.Support;
using ThreeCommerce.Workers.Notifications.Consumers;
using ThreeCommerce.Workers.Notifications.Email;

namespace ThreeCommerce.Workers.Notifications.Tests;

/// <summary>
/// The Notifications consumers no other test named (audit E15): the account emails Identity asks for (verification on
/// <see cref="UserRegistered"/>, reset on <see cref="PasswordResetRequested"/>), the support emails (<see cref="TicketOpened"/>,
/// <see cref="RmaStateChanged"/>) and the ping spine's terminus. Each goes to the event's own address, carries the link
/// or id the customer needs, and points at the configured storefront — never an internal host. Through the MassTransit
/// test harness, so the consumer registrations and message shapes are what production binds.
/// </summary>
public sealed class AccountAndSupportEmailConsumerTests
{
    private const string Storefront = "https://shop.example";

    [Fact]
    public async Task Registration_sends_the_verification_link_to_the_new_account()
    {
        await using var worker = await Worker.StartAsync();

        await worker.PublishAsync(new UserRegistered(Guid.CreateVersion7(), "new.user@example.com", "verify-tok-123"));

        var mail = await worker.SingleEmailAsync();
        Assert.Equal("new.user@example.com", mail.To);
        Assert.Equal("Verify your email address", mail.Subject);
        Assert.Contains($"{Storefront}/verify-email?token=verify-tok-123", mail.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reset_request_sends_the_reset_link_to_the_account_address()
    {
        await using var worker = await Worker.StartAsync();

        await worker.PublishAsync(new PasswordResetRequested(Guid.CreateVersion7(), "forgot@example.com", "reset-tok-456"));

        var mail = await worker.SingleEmailAsync();
        Assert.Equal("forgot@example.com", mail.To);
        Assert.Equal("Reset your password", mail.Subject);
        Assert.Contains($"{Storefront}/reset-password?token=reset-tok-456", mail.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_opened_ticket_confirms_receipt_naming_the_ticket_and_order()
    {
        await using var worker = await Worker.StartAsync();
        var ticket = Guid.CreateVersion7();
        var order = Guid.CreateVersion7();

        await worker.PublishAsync(new TicketOpened(ticket, order, "shopper@example.com", "Damaged on arrival"));

        var mail = await worker.SingleEmailAsync();
        Assert.Equal("shopper@example.com", mail.To);
        Assert.Contains(ticket.ToString(), mail.Body, StringComparison.Ordinal);
        Assert.Contains(order.ToString(), mail.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_return_state_change_tells_the_customer_the_new_state()
    {
        await using var worker = await Worker.StartAsync();
        var rma = Guid.CreateVersion7();

        await worker.PublishAsync(new RmaStateChanged(rma, Guid.CreateVersion7(), "returner@example.com", "Approved"));

        var mail = await worker.SingleEmailAsync();
        Assert.Equal("returner@example.com", mail.To);
        Assert.Equal("Your return/refund request is now Approved", mail.Subject);
        Assert.Contains(rma.ToString(), mail.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pong_is_consumed_and_sends_no_email()
    {
        await using var worker = await Worker.StartAsync();

        await worker.PublishAsync(new PongResponded(Guid.CreateVersion7(), "ordering"));

        Assert.True(await worker.Harness.GetConsumerHarness<PongRespondedConsumer>().Consumed.Any<PongResponded>());
        Assert.Empty(worker.Sender.Sent);
    }

    /// <summary>One worker "process": the consumers on a harness bus, a recording sender. Never restart a harness on the
    /// same provider — build a new one (docs/reference/engineering-gotchas.md, MassTransit test harness).</summary>
    private sealed class Worker : IAsyncDisposable
    {
        private ServiceProvider _services = null!;

        public CapturingSender Sender { get; } = new();

        public ITestHarness Harness { get; private set; } = null!;

        public static async Task<Worker> StartAsync()
        {
            var worker = new Worker();
            worker._services = new ServiceCollection()
                .AddLogging(l => l.SetMinimumLevel(LogLevel.Warning))
                .AddSingleton(new EmailTemplates(Storefront))
                .AddSingleton<IEmailSender>(worker.Sender)
                .AddMassTransitTestHarness(bus =>
                {
                    bus.AddConsumer<UserRegisteredConsumer>();
                    bus.AddConsumer<PasswordResetRequestedConsumer>();
                    bus.AddConsumer<TicketOpenedConsumer>();
                    bus.AddConsumer<RmaStateChangedConsumer>();
                    bus.AddConsumer<PongRespondedConsumer>();
                })
                .BuildServiceProvider(true);
            worker.Harness = worker._services.GetRequiredService<ITestHarness>();
            await worker.Harness.Start();
            return worker;
        }

        public async Task PublishAsync<T>(T message) where T : class
        {
            await Harness.Bus.Publish(message);
            Assert.True(await Harness.Consumed.Any<T>(), $"{typeof(T).Name} was not consumed");
        }

        public async Task<EmailMessage> SingleEmailAsync()
        {
            // Consumed.Any fires as the consumer starts; the send completes within the same consume.
            for (var i = 0; i < 100 && Sender.Sent.IsEmpty; i++)
            {
                await Task.Delay(50);
            }

            return Assert.Single(Sender.Sent);
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.Stop();
            await _services.DisposeAsync();
        }
    }

    private sealed class CapturingSender : IEmailSender
    {
        public ConcurrentQueue<EmailMessage> Sent { get; } = new();

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            Sent.Enqueue(message);
            return Task.CompletedTask;
        }
    }
}
