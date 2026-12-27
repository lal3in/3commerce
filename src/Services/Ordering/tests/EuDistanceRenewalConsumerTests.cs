using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Ordering.Infrastructure.Consumers;
using ContractTaxScheme = ThreeCommerce.BuildingBlocks.Contracts.Tax.Facts.TaxScheme;
using TaxScheme = ThreeCommerce.Ordering.Domain.TaxScheme;

namespace ThreeCommerce.Ordering.Tests;

/// <summary>
/// <see cref="EuDistanceRenewalConsumer"/> (ADR-0063 § 16) had no test (audit E15; the rule itself is
/// <see cref="RenewalDistanceSaleTests"/>). A settled renewal of a line supplied into another Member State adds ONE row to
/// the seller's EU distance-sales running total and announces it to Payments (<see cref="EuDistanceSaleRecorded"/>); a
/// redelivered renewal counts once — an over-count would tip the seller over the EUR 10,000 OSS threshold early. A
/// home-country renewal, or one for an order this service doesn't know, counts nothing.
/// </summary>
public sealed class EuDistanceRenewalConsumerTests
{
    private static readonly DateTimeOffset Settled = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_cross_border_renewal_counts_once_and_is_announced_once()
    {
        await using var flow = await Flow.StartAsync();
        var (order, product) = await flow.AddOrderAsync(jurisdiction: "DE-BY", destination: "FR");

        await flow.RenewAsync(Renewal(order, product, "renew-s-2"));
        await flow.RenewAsync(Renewal(order, product, "renew-s-2"), expectedConsumed: 2); // redelivered

        await using var db = flow.Db();
        var sale = Assert.Single(await db.EuDistanceSales.ToListAsync());
        Assert.Equal((order, "DE", "FR", "renew-s-2", 1_000L), (sale.OrderId, sale.HomeCountry, sale.DestinationCountry, sale.SourceReference, sale.NetMinor));
        var recorded = Assert.Single((await flow.Harness.Published.SelectAsync<EuDistanceSaleRecorded>().ToListAsync())).Context.Message;
        Assert.Equal((order, "renew-s-2", "FR", 1_000L), (recorded.OrderId, recorded.SourceReference, recorded.DestinationCountry, recorded.NetMinor));

        // The next period is a new supply: it counts.
        await flow.RenewAsync(Renewal(order, product, "renew-s-3"), expectedConsumed: 3);
        Assert.Equal(2, await flow.Db().EuDistanceSales.CountAsync());
    }

    [Fact]
    public async Task A_home_country_renewal_or_an_unknown_order_counts_nothing()
    {
        await using var flow = await Flow.StartAsync();
        var (home, product) = await flow.AddOrderAsync(jurisdiction: "DE-BY", destination: "DE");

        await flow.RenewAsync(Renewal(home, product, "renew-h-2"));
        await flow.RenewAsync(Renewal(Guid.CreateVersion7(), Guid.CreateVersion7(), "renew-u-2"), expectedConsumed: 2);

        Assert.Empty(await flow.Db().EuDistanceSales.ToListAsync());
        Assert.Empty((await flow.Harness.Published.SelectAsync<EuDistanceSaleRecorded>().ToListAsync()));
    }

    private static SubscriptionRenewalSettled Renewal(Guid order, Guid product, string reference) => new(
        Guid.CreateVersion7(), null, Guid.CreateVersion7(), order, "s@example.com", product, null, 2,
        Settled.AddMonths(-1), Settled, reference, "EUR", 1_000, 190, 1_190, false, ContractTaxScheme.Domestic, [], Settled);

    private sealed class Flow : IAsyncDisposable
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private ServiceProvider _services = null!;

        public ITestHarness Harness { get; private set; } = null!;

        public static async Task<Flow> StartAsync()
        {
            var flow = new Flow();
            flow._services = new ServiceCollection()
                .AddDbContext<OrderingDbContext>(o => o.UseInMemoryDatabase(flow._name))
                .AddSingleton(TimeProvider.System)
                .AddLogging()
                .AddMassTransitTestHarness(x => x.AddConsumer<EuDistanceRenewalConsumer>())
                .BuildServiceProvider(true);
            flow.Harness = flow._services.GetRequiredService<ITestHarness>();
            await flow.Harness.Start();
            return flow;
        }

        public OrderingDbContext Db() => new(new DbContextOptionsBuilder<OrderingDbContext>().UseInMemoryDatabase(_name).Options);

        public async Task<(Guid Order, Guid Product)> AddOrderAsync(string jurisdiction, string destination)
        {
            var product = Guid.CreateVersion7();
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = Guid.CreateVersion7(),
                Email = "s@example.com",
                Currency = "EUR",
                PaymentIntentId = "pi_1",
                ShipName = "N",
                ShipLine1 = "L",
                ShipCity = "C",
                ShipPostcode = "P",
                ShipCountry = destination,
                TaxScheme = TaxScheme.Domestic,
                TaxJurisdiction = jurisdiction,
                TaxDestinationCountry = destination,
                Lines = [new() { Id = Guid.CreateVersion7(), ProductId = product, Title = "S", Quantity = 1, UnitPriceMinor = 1_000, TaxableBaseMinor = 1_000, TaxDestinationCountry = destination }],
            };
            await using var db = Db();
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            return (order.Id, product);
        }

        /// <summary>Publishes and waits until <paramref name="expectedConsumed"/> renewals were consumed in total.</summary>
        public async Task RenewAsync(SubscriptionRenewalSettled message, int expectedConsumed = 1)
        {
            await Harness.Bus.Publish(message);
            for (var i = 0; i < 200 && (await Harness.Consumed.SelectAsync<SubscriptionRenewalSettled>().Count()) < expectedConsumed; i++)
            {
                await Task.Delay(25);
            }

            Assert.Equal(expectedConsumed, (await Harness.Consumed.SelectAsync<SubscriptionRenewalSettled>().Count()));
            Assert.False(await Harness.Published.Any<Fault<SubscriptionRenewalSettled>>(), "the consumer faulted");
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.Stop();
            await _services.DisposeAsync();
        }
    }
}
