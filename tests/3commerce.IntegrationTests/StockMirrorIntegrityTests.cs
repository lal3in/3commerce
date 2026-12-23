using System.Net;
using System.Net.Http.Json;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Fulfillment.Domain;
using ThreeCommerce.Fulfillment.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit E8 (messaging F7, ADR-0101): Catalog's stock figure is Fulfillment's mirror. A stock change and its availability
/// event commit in ONE transaction (a failure rolls both back), and an operator can republish every key so a corrupted or
/// stale mirror is restored. (The editor ignoring a stale <c>StockQuantity</c> is pinned in <see cref="CatalogAdminTests"/>.)
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class StockMirrorIntegrityTests(Phase4Fixture fixture)
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private sealed class ThrowingPublisher : IPublishEndpoint
    {
        public Task Publish<T>(T message, CancellationToken cancellationToken = default) where T : class =>
            throw new InvalidOperationException("broker outbox write failed");

        public Task Publish<T>(T message, IPipe<PublishContext<T>> publishPipe, CancellationToken cancellationToken = default) where T : class =>
            throw new InvalidOperationException("broker outbox write failed");

        public Task Publish<T>(T message, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) where T : class =>
            throw new InvalidOperationException("broker outbox write failed");

        public Task Publish(object message, CancellationToken cancellationToken = default) => throw new InvalidOperationException("x");

        public Task Publish(object message, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) => throw new InvalidOperationException("x");

        public Task Publish(object message, Type messageType, CancellationToken cancellationToken = default) => throw new InvalidOperationException("x");

        public Task Publish(object message, Type messageType, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) => throw new InvalidOperationException("x");

        public Task Publish<T>(object values, CancellationToken cancellationToken = default) where T : class => throw new InvalidOperationException("x");

        public Task Publish<T>(object values, IPipe<PublishContext<T>> publishPipe, CancellationToken cancellationToken = default) where T : class => throw new InvalidOperationException("x");

        public Task Publish<T>(object values, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) where T : class => throw new InvalidOperationException("x");

        public ConnectHandle ConnectPublishObserver(IPublishObserver observer) => throw new NotSupportedException();
    }

    private async Task<Guid> SeedLocationAsync()
    {
        using var scope = fixture.Fulfillment.Services.CreateScope();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryService>();
        return (await inventory.CreateLocationAsync(
            Tenant, Guid.CreateVersion7(), null, $"E8-{Guid.NewGuid():N}"[..20], LocationKind.TenantWarehouse, default)).Id;
    }

    [Fact]
    public async Task A_stock_change_and_its_availability_event_commit_together_or_not_at_all()
    {
        var locationId = await SeedLocationAsync();
        var productId = Guid.CreateVersion7();

        // The availability step fails after the stock change was written: the change must not survive.
        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
            var inventory = new InventoryService(db, TimeProvider.System, new AvailabilityNotifier(db, new ThrowingPublisher()));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => inventory.SetStockAsync(Tenant, locationId, productId, null, 9, default));
        }

        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
            Assert.False(await db.InventoryItems.AnyAsync(i => i.ProductId == productId), "stock committed without its event");
            Assert.False(await db.Database.SqlQuery<int>(
                $"""SELECT 1 AS "Value" FROM fulfillment."AvailabilityVersions" WHERE "ProductId" = {productId}""").AnyAsync());
        }

        // The healthy path commits both: the row, and an outbox message for the event.
        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryService>();
            await inventory.SetStockAsync(Tenant, locationId, productId, null, 9, default);
        }

        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
            Assert.Equal(9, (await db.InventoryItems.AsNoTracking().SingleAsync(i => i.ProductId == productId)).QuantityOnHand);
        }
    }

    [Fact]
    public async Task Republishing_availability_restores_a_corrupted_catalog_mirror_and_is_audited_and_permission_gated()
    {
        var locationId = await SeedLocationAsync();
        var (productId, variantId) = await SeedCatalogVariantAsync();
        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<InventoryService>()
                .SetStockAsync(Tenant, locationId, productId, variantId, 12, default);
        }

        await WaitForMirrorAsync(variantId, 12);

        // Corrupt the mirror (stale form, lost event, restore from backup ...): wrong figure, version reset.
        using (var scope = fixture.Catalog.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            await db.Variants.Where(v => v.Id == variantId)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.StockQuantity, 999).SetProperty(v => v.StockVersion, (long?)null));
        }

        // Without the permission the sweep is refused and the mirror stays corrupted.
        var support = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "support");
        using (var denied = Operator(support))
        {
            var refusal = await denied.PostAsync("/admin/inventory/republish-availability", null);
            Assert.Equal(HttpStatusCode.Forbidden, refusal.StatusCode);
        }

        await Task.Delay(500);
        Assert.Equal(999, await MirrorAsync(variantId));

        var ops = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "ops");
        using (var allowed = Operator(ops))
        {
            var ok = await allowed.PostAsync("/admin/inventory/republish-availability", null);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.True((await ok.Content.ReadFromJsonAsync<RepublishDto>())!.Republished >= 1);
        }

        await WaitForMirrorAsync(variantId, 12);

        using var audit = fixture.Audit.CreateClient();
        audit.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName,
            fixture.MintInternalClaims(Guid.CreateVersion7(), InternalClaimsAuth.MasterRole, tenantId: Tenant.ToString()));
        await Eventually.UntilAsync(
            async () => (await audit.GetFromJsonAsync<List<AuditDto>>(
                    $"/admin/audit?tenantId={Tenant}&action=fulfillment.inventory.republish_availability") ?? [])
                .Any(e => e.ActorId == ops && e.Outcome == "Success"),
            () => new TimeoutException("No audit entry for the availability republish."),
            TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(250));
    }

    private sealed record RepublishDto(int Republished);

    private sealed record AuditDto(Guid ActorId, string Outcome);

    private HttpClient Operator(Guid user)
    {
        var client = fixture.Fulfillment.CreateClient();
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(user, "admin"));
        return client;
    }

    private async Task<(Guid ProductId, Guid VariantId)> SeedCatalogVariantAsync()
    {
        using var scope = fixture.Catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var categoryId = Guid.CreateVersion7();
        db.Categories.Add(new Category { Id = categoryId, TenantId = Tenant, Slug = $"cat-{categoryId:N}", Name = "E8" });
        var productId = Guid.CreateVersion7();
        var variantId = Guid.CreateVersion7();
        db.Products.Add(new Product
        {
            Id = productId,
            TenantId = Tenant,
            Slug = $"e8-{productId:N}",
            Title = "E8",
            Brand = "B",
            CategoryId = categoryId,
            Variants = [new Variant { Id = variantId, Sku = $"e8-{variantId:N}", PriceMinor = 1000, Currency = "EUR", StockQuantity = 0 }],
        });
        await db.SaveChangesAsync();
        return (productId, variantId);
    }

    private async Task<int> MirrorAsync(Guid variantId)
    {
        using var scope = fixture.Catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        return (await db.Variants.AsNoTracking().SingleAsync(v => v.Id == variantId)).StockQuantity;
    }

    private Task WaitForMirrorAsync(Guid variantId, int expected) => Eventually.UntilAsync(
        async () => await MirrorAsync(variantId) == expected,
        () => new TimeoutException($"Catalog's mirror of {variantId} never reached {expected}."),
        TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(250));
}
