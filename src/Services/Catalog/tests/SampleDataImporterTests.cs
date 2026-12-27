using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure.Importers;

namespace ThreeCommerce.Catalog.Tests;

/// <summary>
/// The sample import is incremental (audit C6): a stored product that already matches its import row is not changed, so
/// a re-import writes and re-announces nothing for it. Re-importing the unchanged 10k-row sample used to rewrite and
/// publish every product, which pushed the request past the gateway timeout on a long-lived dev DB.
/// </summary>
public class SampleDataImporterTests
{
    private static readonly Guid Category = Guid.CreateVersion7();

    [Fact]
    public void A_row_that_matches_the_stored_product_changes_nothing()
    {
        var product = Imported(out var row);
        var updatedAt = product.UpdatedAt;

        Assert.False(Apply(product, row));

        Assert.Equal(updatedAt, product.UpdatedAt);
    }

    [Fact]
    public void A_changed_title_or_price_is_applied_and_reported()
    {
        var product = Imported(out var row);

        Assert.True(Apply(product, row with { Title = "Renamed" }));
        Assert.Equal("Renamed", product.Title);

        Assert.True(Apply(product, row with { Title = "Renamed", BasePrice = row.BasePrice + 100 }));
        Assert.Equal(row.BasePrice + 100, product.Variants[0].PriceMinor);
        Assert.Equal(row.BasePrice + 600, product.Variants[1].PriceMinor);
        // The per-currency shelf prices follow the base (EUR factor 1.0).
        Assert.Equal(row.BasePrice + 100, product.Variants[0].Prices.Single(p => p.Currency == "EUR").PriceMinor);

        Assert.False(Apply(product, row with { Title = "Renamed", BasePrice = row.BasePrice + 100 }));
    }

    [Fact]
    public void A_missing_currency_price_or_a_changed_attribute_is_a_change()
    {
        var product = Imported(out var row);
        var aud = product.Variants[0].Prices.Single(p => p.Currency == "AUD");
        product.Variants[0].Prices.Remove(aud);

        Assert.True(Apply(product, row));
        Assert.Contains(product.Variants[0].Prices, p => p.Currency == "AUD");

        Assert.True(Apply(product, row with { Attributes = new() { ["color"] = "red", ["size"] = "m", ["material"] = "steel" } }));
        Assert.False(Apply(product, row with { Attributes = new() { ["color"] = "red", ["size"] = "m", ["material"] = "steel" } }));
    }

    // Audit E18: the stored variants load in no guaranteed order (an unordered Include reads them in heap order). Pricing
    // them by list position swapped a multi-variant product's prices on a re-import and re-announced it every time.
    [Fact]
    public void Variants_loaded_in_another_order_keep_their_own_prices_and_change_nothing()
    {
        var product = Imported(out var row);
        product.Variants.Reverse();

        Assert.False(Apply(product, row));

        Assert.Equal(row.BasePrice, product.Variants.Single(v => v.Sku == "SKU-00003-0").PriceMinor);
        Assert.Equal(row.BasePrice + 500, product.Variants.Single(v => v.Sku == "SKU-00003-1").PriceMinor);
    }

    [Fact]
    public void A_variant_the_importer_did_not_create_is_not_repriced()
    {
        var product = Imported(out var row);
        var operatorVariant = new Variant { Id = Guid.CreateVersion7(), ProductId = product.Id, Sku = "OP-GIFT-WRAP", Currency = "EUR", PriceMinor = 99 };
        product.Variants.Insert(0, operatorVariant);

        Assert.False(Apply(product, row));

        Assert.Equal(99, operatorVariant.PriceMinor);
        Assert.Empty(operatorVariant.Prices);
    }

    private sealed record Row(
        string Title, string Brand, string Description, ProductType Type, Dictionary<string, string> Attributes,
        List<string> Images, long BasePrice);

    private static bool Apply(Product product, Row row) =>
        SampleDataImporter.ApplyRow(
            product, row.Title, row.Brand, row.Description, row.Type, Category, row.Attributes, row.Images, row.BasePrice);

    /// <summary>A product as the importer stores it, plus the row it came from.</summary>
    private static Product Imported(out Row row)
    {
        row = new Row(
            "Acme Compact Lamp 3", "Acme", "The Acme Compact Lamp 3.", ProductType.Physical,
            new() { ["color"] = "black", ["size"] = "s", ["material"] = "steel" },
            ["https://picsum.photos/seed/p-00003/600/600"], 2500);
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = Guid.CreateVersion7(),
            Slug = "p-00003-acme-compact-lamp-3",
            Title = "placeholder",
            Brand = "placeholder",
            UpdatedAt = DateTimeOffset.UnixEpoch,
        };
        for (var v = 0; v < 2; v++)
        {
            product.Variants.Add(new Variant { Id = Guid.CreateVersion7(), ProductId = product.Id, Sku = $"SKU-00003-{v}", Currency = "EUR" });
        }

        // The first import of the row (everything differs from the blank product), then it is "stored".
        Assert.True(Apply(product, row));
        product.UpdatedAt = DateTimeOffset.UnixEpoch;
        return product;
    }
}
