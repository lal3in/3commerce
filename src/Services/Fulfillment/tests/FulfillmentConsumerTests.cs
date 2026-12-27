using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.Fulfillment.Domain;
using ThreeCommerce.Fulfillment.Infrastructure;
using ThreeCommerce.Fulfillment.Infrastructure.Consumers;

namespace ThreeCommerce.Fulfillment.Tests;

/// <summary>
/// Two Fulfillment consumers no test named (audit E15), on the harness bus with the real <see cref="CarrierService"/>:
/// <list type="bullet">
/// <item><see cref="OrderDeliveredConsumer"/> — Ordering reporting an order delivered closes ALL its shipments (a
/// collect-at-warehouse shipment included), leaves other orders alone, and is a no-op on redelivery or for an order with
/// no shipments.</item>
/// <item><see cref="FulfillmentStorefrontDuplicatedConsumer"/> — a duplicated storefront gets the source store's carrier
/// accounts (carrier, credential reference, status, default) as its own rows, publishes the new store's carrier readiness,
/// and a redelivery clones nothing twice; tenant-level or other stores' carriers are not copied.</item>
/// </list>
/// </summary>
public sealed class FulfillmentConsumerTests
{
    private static readonly Guid Tenant = Guid.Parse("0196f000-0000-7000-8000-00000000e15f");

    [Fact]
    public async Task Order_delivered_closes_every_shipment_of_that_order_only()
    {
        await using var flow = await Flow.StartAsync();
        var order = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await flow.AddShipmentsAsync(
            Shipment(order, ShipmentStatus.Dispatched, "warehouse"),
            Shipment(order, ShipmentStatus.Created, "collect-at-warehouse"),
            Shipment(other, ShipmentStatus.Dispatched, "warehouse"));

        await flow.PublishAsync(new OrderDelivered(order, Tenant, Guid.CreateVersion7()));

        var statuses = await flow.StatusesAsync();
        Assert.All(statuses.Where(s => s.OrderId == order), s => Assert.Equal(ShipmentStatus.Delivered, s.Status));
        Assert.Equal(ShipmentStatus.Dispatched, statuses.Single(s => s.OrderId == other).Status);

        // Redelivered, and an order with no shipments (digital-only): harmless no-ops.
        await flow.PublishAsync(new OrderDelivered(order, Tenant, Guid.CreateVersion7()), expectedConsumed: 2);
        await flow.PublishAsync(new OrderDelivered(Guid.CreateVersion7(), Tenant, Guid.CreateVersion7()), expectedConsumed: 3);
        Assert.Equal(statuses, await flow.StatusesAsync());
    }

    [Fact]
    public async Task A_duplicated_storefront_gets_the_source_stores_carriers_once()
    {
        await using var flow = await Flow.StartAsync();
        var source = Guid.CreateVersion7();
        var copy = Guid.CreateVersion7();
        var unrelated = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var auspost = CarrierIntegration.Configure(Tenant, source, CarrierCode.AustraliaPost, "secret-ref/auspost", now);
        auspost.Activate(now);
        auspost.MarkDefault(now);
        var dhl = CarrierIntegration.Configure(Tenant, source, CarrierCode.Dhl, "secret-ref/dhl", now); // still Draft
        await flow.AddCarriersAsync(auspost, dhl, CarrierIntegration.Configure(Tenant, unrelated, CarrierCode.Fake, null, now));

        await flow.PublishAsync(new StorefrontDuplicated(Tenant, source, copy, "Copy"));

        var cloned = (await flow.CarriersAsync()).Where(c => c.StorefrontId == copy).OrderBy(c => c.Carrier).ToList();
        Assert.Equal(
            [(CarrierCode.AustraliaPost, "secret-ref/auspost", CarrierIntegrationStatus.Active, true),
             (CarrierCode.Dhl, "secret-ref/dhl", CarrierIntegrationStatus.Draft, false)],
            cloned.Select(c => (c.Carrier, c.CredentialRef, c.Status, c.IsDefault)).ToArray());
        Assert.DoesNotContain(cloned, c => c.Id == auspost.Id || c.Id == dhl.Id); // new rows, not moved ones
        var readiness = Assert.Single((await flow.Harness.Published.SelectAsync<StorefrontCarrierReadinessChanged>().ToListAsync())).Context.Message;
        Assert.Equal((Tenant, copy, true), (readiness.TenantId, readiness.StorefrontId, readiness.HasActiveCarrier));

        await flow.PublishAsync(new StorefrontDuplicated(Tenant, source, copy, "Copy"), expectedConsumed: 2); // redelivered
        Assert.Equal(2, (await flow.CarriersAsync()).Count(c => c.StorefrontId == copy));
    }

    private static Shipment Shipment(Guid order, ShipmentStatus status, string source) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = Tenant,
        OrderId = order,
        FulfillmentSource = source,
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class Flow : IAsyncDisposable
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private ServiceProvider _services = null!;

        public ITestHarness Harness { get; private set; } = null!;

        public static async Task<Flow> StartAsync()
        {
            var flow = new Flow();
            flow._services = new ServiceCollection()
                .AddDbContext<FulfillmentDbContext>(o => o.UseInMemoryDatabase(flow._name))
                .AddSingleton(TimeProvider.System)
                .AddScoped<CarrierService>()
                .AddLogging()
                .AddMassTransitTestHarness(x =>
                {
                    x.AddConsumer<OrderDeliveredConsumer>();
                    x.AddConsumer<FulfillmentStorefrontDuplicatedConsumer>();
                })
                .BuildServiceProvider(true);
            flow.Harness = flow._services.GetRequiredService<ITestHarness>();
            await flow.Harness.Start();
            return flow;
        }

        private FulfillmentDbContext Db() => new(new DbContextOptionsBuilder<FulfillmentDbContext>().UseInMemoryDatabase(_name).Options);

        public async Task AddShipmentsAsync(params Shipment[] shipments)
        {
            await using var db = Db();
            db.Shipments.AddRange(shipments);
            await db.SaveChangesAsync();
        }

        public async Task AddCarriersAsync(params CarrierIntegration[] carriers)
        {
            await using var db = Db();
            db.CarrierIntegrations.AddRange(carriers);
            await db.SaveChangesAsync();
        }

        public async Task<List<(Guid OrderId, Guid Id, ShipmentStatus Status)>> StatusesAsync()
        {
            await using var db = Db();
            return (await db.Shipments.AsNoTracking().OrderBy(s => s.Id).ToListAsync()).Select(s => (s.OrderId, s.Id, s.Status)).ToList();
        }

        public async Task<List<CarrierIntegration>> CarriersAsync()
        {
            await using var db = Db();
            return await db.CarrierIntegrations.AsNoTracking().ToListAsync();
        }

        /// <summary>Publishes and waits until <paramref name="expectedConsumed"/> messages of that type were consumed in total.</summary>
        public async Task PublishAsync<T>(T message, int expectedConsumed = 1) where T : class
        {
            await Harness.Bus.Publish(message);
            for (var i = 0; i < 200 && (await Harness.Consumed.SelectAsync<T>().Count()) < expectedConsumed; i++)
            {
                await Task.Delay(25);
            }

            Assert.Equal(expectedConsumed, (await Harness.Consumed.SelectAsync<T>().Count()));
            Assert.False(await Harness.Published.Any<Fault<T>>(), $"{typeof(T).Name} faulted");
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.Stop();
            await _services.DisposeAsync();
        }
    }
}
