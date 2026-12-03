using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// A checkout retry re-attaching to its order (ADR-0074, audit A4): when the order already has its Payment, the consumer
/// asks the PSP again under the SAME idempotency key with EXACTLY the first call's parameters — SetupFutureUsage included,
/// which it used to drop (Stripe refuses a reused key whose parameters differ) — and never persists a second Payment.
/// </summary>
public class CheckoutReattachAuthorizeTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_re_sent_authorization_repeats_the_first_psp_call_and_keeps_one_payment(bool saveRequested, bool expectedSetupFutureUsage)
    {
        var name = Guid.NewGuid().ToString();
        var orderId = Guid.CreateVersion7();
        await using (var db = NewDb(name))
        {
            db.Payments.Add(new Payment
            {
                Id = Guid.CreateVersion7(),
                OrderId = orderId,
                PaymentIntentId = "pi_first",
                AmountMinor = 5_000,
                Currency = "EUR",
                Status = PaymentStatus.Pending,
                ProviderCustomerId = "cus_member",
                ProviderPaymentMethodId = "pm_saved",
                SavePaymentMethodRequested = saveRequested,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var stripe = new RecordingProvider { ProviderKey = "stripe" };
        var key = orderId.ToString();
        await AuthorizeAsync(name, stripe, new AuthorizePayment(orderId, 5_000, "EUR", key, SavePaymentMethod: saveRequested));

        var request = Assert.Single(stripe.Requests);
        Assert.Equal(key, request.IdempotencyKey);
        Assert.Equal(5_000, request.AmountMinor);
        Assert.Equal("cus_member", request.ProviderCustomerId);
        Assert.Equal("pm_saved", request.ProviderPaymentMethodId);
        Assert.Equal(expectedSetupFutureUsage, request.SetupFutureUsage);
        await using var check = NewDb(name);
        Assert.Equal(1, await check.Payments.CountAsync(p => p.OrderId == orderId));
    }

    private static PaymentsDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(name).Options);

    private static async Task AuthorizeAsync(string name, RecordingProvider stripe, AuthorizePayment message)
    {
        IConfiguration config = PaymentTestSupport.Config(("Payments:Mode", "Sandbox"));
        var modes = new PaymentModeResolver(config, PaymentTestSupport.Env(Environments.Development));
        await using var services = new ServiceCollection()
            .AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase(name))
            .AddSingleton(config)
            .AddSingleton(modes)
            .AddSingleton<IPaymentProviderRegistry>(new PaymentProviderRegistry([stripe], modes))
            .AddSingleton(TimeProvider.System)
            .AddLogging()
            .AddMassTransitTestHarness(x => x.AddConsumer<AuthorizePaymentConsumer>())
            .BuildServiceProvider(true);
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.GetRequestClient<AuthorizePayment>().GetResponse<AuthorizePaymentResult>(message);
        }
        finally
        {
            await harness.Stop();
        }
    }
}
