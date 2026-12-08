using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Tests;

/// <summary>
/// The server-built shipment groups of a shipping quote (ADR-0080): a line ships from its offer's supplier warehouse,
/// else from the default origin, with its catalogue shipping unit — nothing comes from the client.
/// </summary>
public class ShipmentPlanTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();

    private static OfferCopy Offer(Guid supplierId, FulfilmentType fulfilment = FulfilmentType.Warehouse) => new()
    {
        OfferId = Guid.CreateVersion7(),
        TenantId = Tenant,
        ProductId = Guid.CreateVersion7(),
        SupplierId = supplierId,
        FulfilmentType = fulfilment,
        Active = true,
        Currency = "EUR",
    };

    private static SupplierWarehouseCopy Warehouse(Guid supplierId, string country) => new()
    {
        SupplierId = supplierId,
        TenantId = Tenant,
        Name = "DC",
        Line1 = "1 St",
        City = "City",
        Postcode = "1000",
        CountryCode = country,
    };

    private static ProductVariantCopy Unit(int weight) => new()
    {
        VariantId = Guid.CreateVersion7(),
        ProductId = Guid.CreateVersion7(),
        Sku = "S",
        Currency = "EUR",
        ShipWeightGrams = weight,
        ShipLengthMm = 300,
        ShipWidthMm = 200,
        ShipHeightMm = 100,
    };

    [Fact]
    public void Lines_group_by_their_supplier_warehouse_and_the_rest_ship_from_the_default_origin()
    {
        var hamburg = Guid.CreateVersion7();
        var dropshipper = Guid.CreateVersion7();
        var noWarehouse = Guid.CreateVersion7();
        var warehouses = new Dictionary<Guid, SupplierWarehouseCopy>
        {
            [hamburg] = Warehouse(hamburg, "de"),
            [dropshipper] = Warehouse(dropshipper, "US"),
        };
        var unit = Unit(1_200);

        var groups = ShipmentPlan.Groups(
            [
                new(Guid.CreateVersion7(), unit.VariantId, 3, Offer(hamburg), unit),
                new(Guid.CreateVersion7(), null, 1, Offer(dropshipper, FulfilmentType.Dropship), null),
                new(Guid.CreateVersion7(), null, 2, Offer(noWarehouse), null),
                new(Guid.CreateVersion7(), null, 1, null, null),
                new(Guid.CreateVersion7(), null, 0, Offer(hamburg), null), // nothing to ship
            ],
            warehouses);

        Assert.Equal(3, groups.Count);
        var fromHamburg = Assert.Single(groups, g => g.OriginKey == hamburg.ToString("N"));
        Assert.Equal("DE", fromHamburg.Origin!.Country);
        var item = Assert.Single(fromHamburg.Items);
        Assert.Equal((3, 1_200, 300, 200, 100), (item.Quantity, item.WeightGrams, item.LengthMm, item.WidthMm, item.HeightMm));
        Assert.Equal("US", Assert.Single(groups, g => g.OriginKey == dropshipper.ToString("N")).Origin!.Country);
        var fallback = Assert.Single(groups, g => g.OriginKey == ShipmentPlan.DefaultOriginKey);
        Assert.Null(fallback.Origin);
        Assert.Equal(2, fallback.Items.Count);
        Assert.All(fallback.Items, i => Assert.Null(i.WeightGrams));
    }

    [Fact]
    public void The_same_cart_always_builds_the_same_groups()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var warehouses = new Dictionary<Guid, SupplierWarehouseCopy> { [a] = Warehouse(a, "DE"), [b] = Warehouse(b, "AU") };
        var first = ShipmentPlan.Groups([new(Guid.CreateVersion7(), null, 1, Offer(b), null), new(Guid.CreateVersion7(), null, 1, Offer(a), null)], warehouses);
        Assert.Equal(first.Select(g => g.OriginKey).Order(StringComparer.Ordinal), first.Select(g => g.OriginKey));
    }
}
