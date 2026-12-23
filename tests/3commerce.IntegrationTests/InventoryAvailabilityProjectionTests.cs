using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Catalog.Infrastructure.Consumers;

namespace ThreeCommerce.IntegrationTests;

/// <summary>mt4_2: Catalog mirrors Fulfillment-owned availability onto its variant read model (ADR-0028), never stepping
/// back to an older availability version (ADR-0100).</summary>
[Trait("Category", "Integration")]
[Collection(Phase2Collection.Name)]
public class InventoryAvailabilityProjectionTests(Phase2Fixture fixture) : IAsyncLifetime
{
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<ThreeCommerce.Catalog.Api.IApiMarker> _catalog = null!;

    public Task InitializeAsync()
    {
        _catalog = fixture.CreateCatalogFactory();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _catalog.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Availability_event_overwrites_the_variant_stock_read_model()
    {
        using var scope = _catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var variantId = await SeedVariantAsync(db);

        await InventoryAvailabilityConsumer.ApplyAsync(db, variantId, 42, null, default);

        var reloaded = await db.Variants.FindAsync(variantId);
        Assert.Equal(42, reloaded!.StockQuantity);

        // Idempotent absolute overwrite (not additive).
        await InventoryAvailabilityConsumer.ApplyAsync(db, variantId, 7, null, default);
        await db.Entry(reloaded).ReloadAsync();
        Assert.Equal(7, reloaded.StockQuantity);
    }

    // ADR-0100 (audit E7): the outbox delivers in parallel, so v2 can arrive before v1.
    [Theory]
    [InlineData(true)]  // v2 then v1: the overtaken v1 is dropped
    [InlineData(false)] // v1 then v2: in order, v2 wins
    public async Task An_older_availability_version_never_overwrites_a_newer_one(bool newerFirst)
    {
        using var scope = _catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var variantId = await SeedVariantAsync(db);
        (int Available, long Version) v1 = (10, 1_000), v2 = (3, 1_001);

        foreach (var (available, version) in newerFirst ? new[] { v2, v1 } : new[] { v1, v2 })
        {
            await InventoryAvailabilityConsumer.ApplyAsync(db, variantId, available, version, default);
        }

        var stored = await db.Variants.AsNoTracking().SingleAsync(v => v.Id == variantId);
        Assert.Equal((3, 1_001L), (stored.StockQuantity, stored.StockVersion));

        // A redelivery of the held version (a tie) rewrites the same figure.
        await InventoryAvailabilityConsumer.ApplyAsync(db, variantId, 3, 1_001, default);
        stored = await db.Variants.AsNoTracking().SingleAsync(v => v.Id == variantId);
        Assert.Equal((3, 1_001L), (stored.StockQuantity, stored.StockVersion));
    }

    [Fact]
    public async Task An_unversioned_message_applies_only_until_a_versioned_one_has()
    {
        using var scope = _catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var variantId = await SeedVariantAsync(db);

        await InventoryAvailabilityConsumer.ApplyAsync(db, variantId, 5, null, default);   // legacy publisher, nothing held: applies
        await InventoryAvailabilityConsumer.ApplyAsync(db, variantId, 8, 2_000, default);  // versioned: applies
        await InventoryAvailabilityConsumer.ApplyAsync(db, variantId, 99, null, default);  // legacy after versioned: oldest, dropped

        var stored = await db.Variants.AsNoTracking().SingleAsync(v => v.Id == variantId);
        Assert.Equal((8, 2_000L), (stored.StockQuantity, stored.StockVersion));
    }

    private static async Task<Guid> SeedVariantAsync(CatalogDbContext db)
    {
        var tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var variantId = Guid.CreateVersion7();
        var categoryId = Guid.CreateVersion7();
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant, Slug = $"cat-{categoryId:N}", Name = "Cat" });
        db.Products.Add(new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Slug = $"p-{variantId:N}",
            Title = "P",
            Brand = "B",
            CategoryId = categoryId,
            Variants = [new Variant { Id = variantId, Sku = $"sku-{variantId:N}", PriceMinor = 1000, Currency = "EUR", StockQuantity = 0 }],
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return variantId;
    }

    [Fact]
    public async Task Product_level_availability_is_ignored()
    {
        using var scope = _catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        // No variant id → no-op, must not throw.
        await InventoryAvailabilityConsumer.ApplyAsync(db, null, 99, 1, default);
    }
}
