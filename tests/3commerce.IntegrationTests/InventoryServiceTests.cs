using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.Fulfillment.Domain;
using ThreeCommerce.Fulfillment.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>mt4_1: inventory locations + the on-hand stock feed against a real Postgres.</summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class InventoryServiceTests(Phase4Fixture fixture)
{
    private async Task<T> WithServiceAsync<T>(Func<InventoryService, Task<T>> work)
    {
        using var scope = fixture.Fulfillment.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<InventoryService>());
    }

    [Fact]
    public async Task Stock_feed_is_find_or_create_per_product_variant_location()
    {
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();
        var variant = Guid.NewGuid();

        var location = await WithServiceAsync(s =>
            s.CreateLocationAsync(tenant, Guid.NewGuid(), null, "DC1", LocationKind.TenantWarehouse, default));

        // First feed creates the row; second feed for the same tuple updates it (no duplicate).
        await WithServiceAsync(s => s.SetStockAsync(tenant, location.Id, product, variant, 10, default));
        await WithServiceAsync(s => s.SetStockAsync(tenant, location.Id, product, variant, 25, default));
        // A different variant is a distinct row.
        await WithServiceAsync(s => s.SetStockAsync(tenant, location.Id, product, Guid.NewGuid(), 4, default));

        var rows = await WithServiceAsync(s => s.ListStockAsync(tenant, product, default));
        Assert.Equal(2, rows.Count);
        Assert.Equal(25, rows.Single(r => r.VariantId == variant).QuantityOnHand);
    }

    [Fact]
    public async Task Stock_feed_publishes_availability_to_the_broker()
    {
        // Regression: AvailabilityNotifier runs AFTER its caller's SaveChangesAsync, and the bus
        // outbox (UseBusOutbox) only ships publishes when the DbContext is saved — without the
        // notifier's own save, the event stayed in unsaved outbox rows and Catalog's stock mirror
        // never updated. This asserts the event actually reaches RabbitMQ, not just the DbContext.
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();
        var variant = Guid.NewGuid();

        var received = new TaskCompletionSource<InventoryAvailabilityChanged>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            cfg.Host(new Uri(fixture.RabbitMqUri));
            cfg.ReceiveEndpoint($"availability-probe-{Guid.NewGuid():N}", endpoint =>
            {
                endpoint.AutoDelete = true;
                endpoint.Durable = false;
                endpoint.Handler<InventoryAvailabilityChanged>(context =>
                {
                    if (context.Message.VariantId == variant)
                    {
                        received.TrySetResult(context.Message);
                    }

                    return Task.CompletedTask;
                });
            });
        });
        await probe.StartAsync();
        try
        {
            var location = await WithServiceAsync(s =>
                s.CreateLocationAsync(tenant, Guid.NewGuid(), null, "DC-probe", LocationKind.TenantWarehouse, default));
            await WithServiceAsync(s => s.SetStockAsync(tenant, location.Id, product, variant, 42, default));

            // The outbox delivery service polls; give it a generous window before calling it dropped.
            var message = await received.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(42, message.Available);
            Assert.Equal(product, message.ProductId);
        }
        finally
        {
            await probe.StopAsync();
        }
    }

    [Fact]
    public async Task Concurrent_stock_changes_publish_distinct_versions_and_the_highest_carries_the_final_quantity()
    {
        // ADR-0100 (audit E7): Catalog keeps the availability with the highest Version, whatever order the outbox delivers
        // in — so the highest version must always carry the LATEST quantity, even when notifiers of one key race.
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();
        var variant = Guid.NewGuid();
        var startedMicros = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds() * 1000;

        var seen = new System.Collections.Concurrent.ConcurrentQueue<InventoryAvailabilityChanged>();
        var probe = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            cfg.Host(new Uri(fixture.RabbitMqUri));
            cfg.ReceiveEndpoint($"availability-version-probe-{Guid.NewGuid():N}", endpoint =>
            {
                endpoint.AutoDelete = true;
                endpoint.Durable = false;
                endpoint.Handler<InventoryAvailabilityChanged>(context =>
                {
                    if (context.Message.VariantId == variant)
                    {
                        seen.Enqueue(context.Message);
                    }

                    return Task.CompletedTask;
                });
            });
        });
        await probe.StartAsync();
        try
        {
            var location = await WithServiceAsync(s =>
                s.CreateLocationAsync(tenant, Guid.NewGuid(), null, "DC-version", LocationKind.TenantWarehouse, default));
            await WithServiceAsync(s => s.SetStockAsync(tenant, location.Id, product, variant, 1, default));
            await Task.WhenAll(Enumerable.Range(2, 8).Select(onHand =>
                WithServiceAsync(s => s.SetStockAsync(tenant, location.Id, product, variant, onHand, default))));

            await Eventually.UntilAsync(
                () => Task.FromResult(seen.Count >= 9),
                () => new TimeoutException($"Only {seen.Count} of 9 availability events arrived."),
                TimeSpan.FromSeconds(30));

            var final = (await WithServiceAsync(s => s.ListStockAsync(tenant, product, default))).Single().QuantityOnHand;
            var versions = seen.Select(m => m.Version).ToList();
            Assert.All(versions, v => Assert.True(v >= startedMicros, $"version {v} is not a database-clock microsecond count"));
            Assert.Equal(versions.Count, versions.Distinct().Count());
            Assert.Equal(final, seen.MaxBy(m => m.Version)!.Available);
        }
        finally
        {
            await probe.StopAsync();
        }
    }

    [Fact]
    public async Task Stock_feed_rejects_a_location_from_another_tenant()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var location = await WithServiceAsync(s =>
            s.CreateLocationAsync(tenantA, Guid.NewGuid(), null, "DC-A", LocationKind.SupplierDirect, default));

        await Assert.ThrowsAsync<FulfillmentRuleException>(() =>
            WithServiceAsync(s => s.SetStockAsync(tenantB, location.Id, Guid.NewGuid(), null, 5, default)));
    }

    [Fact]
    public async Task Available_sums_active_locations_and_excludes_inactive()
    {
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();

        var active = await WithServiceAsync(s =>
            s.CreateLocationAsync(tenant, Guid.NewGuid(), null, "Active", LocationKind.TenantWarehouse, default));
        var inactiveLoc = await WithServiceAsync(s =>
            s.CreateLocationAsync(tenant, Guid.NewGuid(), null, "Inactive", LocationKind.ThirdPartyForwarder, default));

        await WithServiceAsync(s => s.SetStockAsync(tenant, active.Id, product, null, 7, default));
        await WithServiceAsync(s => s.SetStockAsync(tenant, inactiveLoc.Id, product, null, 100, default));

        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
            var loc = await db.InventoryLocations.FindAsync(inactiveLoc.Id);
            loc!.Deactivate();
            await db.SaveChangesAsync();
        }

        var available = await WithServiceAsync(s => s.AvailableAsync(tenant, product, null, default));
        Assert.Equal(7, available); // inactive location's 100 is excluded
    }
}
