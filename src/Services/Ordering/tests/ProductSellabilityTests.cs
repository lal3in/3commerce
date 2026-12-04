using Microsoft.AspNetCore.Http;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.Ordering.Api.Endpoints;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Tests;

/// <summary>
/// ADR-0079 (audit money F8 / F9 / F10, security F-B, messaging F2): Ordering sells a product on a storefront only
/// while Catalog says it is Active and published there, never prices a line in another currency, and computes the
/// storefront discount in integers.
/// </summary>
public class ProductSellabilityTests
{
    private static readonly Guid Product = Guid.CreateVersion7();
    private static readonly Guid Store = Guid.CreateVersion7();
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private static ProductStatusCopy Status(ProductSaleStatus status) =>
        new() { ProductId = Product, TenantId = Tenant, Status = status, AsOf = T0 };

    private static ProductPublicationCopy Publication(Guid store, bool published) =>
        new() { ProductId = Product, StorefrontId = store, TenantId = Tenant, Published = published, AsOf = T0 };

    [Fact]
    public void An_active_product_published_on_the_store_is_sellable() =>
        Assert.Equal(ProductUnavailableReason.None,
            ProductSellability.Check(Status(ProductSaleStatus.Active), Store, [Publication(Store, true)]));

    [Fact]
    public void An_inactive_product_is_not_sellable_even_when_published() =>
        Assert.Equal(ProductUnavailableReason.Inactive,
            ProductSellability.Check(Status(ProductSaleStatus.Inactive), Store, [Publication(Store, true)]));

    [Fact]
    public void A_deleted_product_is_not_sellable() =>
        Assert.Equal(ProductUnavailableReason.Deleted,
            ProductSellability.Check(Status(ProductSaleStatus.Deleted), Store, [Publication(Store, true)]));

    [Fact]
    public void An_unknown_status_fails_closed() =>
        Assert.Equal(ProductUnavailableReason.Inactive, ProductSellability.Check(null, Store, [Publication(Store, true)]));

    [Fact]
    public void A_product_unpublished_or_never_published_on_this_store_is_not_sellable_here()
    {
        var active = Status(ProductSaleStatus.Active);
        Assert.Equal(ProductUnavailableReason.NotPublished, ProductSellability.Check(active, Store, [Publication(Store, false)]));
        Assert.Equal(ProductUnavailableReason.NotPublished, ProductSellability.Check(active, Store, []));
        // Published on ANOTHER store does not sell it here.
        Assert.Equal(ProductUnavailableReason.NotPublished, ProductSellability.Check(active, Store, [Publication(Guid.CreateVersion7(), true)]));
    }

    [Fact]
    public void Without_a_store_context_only_the_status_is_checked()
    {
        Assert.Equal(ProductUnavailableReason.None, ProductSellability.Check(Status(ProductSaleStatus.Active), null, []));
        Assert.Equal(ProductUnavailableReason.Inactive, ProductSellability.Check(Status(ProductSaleStatus.Inactive), null, []));
    }

    [Fact]
    public void An_older_status_never_overwrites_a_newer_one_and_deleted_is_terminal()
    {
        var copy = Status(ProductSaleStatus.Inactive);
        Assert.False(copy.Apply(Tenant, ProductSaleStatus.Active, T0.AddSeconds(-1)));
        Assert.Equal(ProductSaleStatus.Inactive, copy.Status);

        Assert.True(copy.Apply(Tenant, ProductSaleStatus.Active, T0.AddSeconds(1)));
        Assert.Equal(ProductSaleStatus.Active, copy.Status);

        Assert.True(copy.Apply(Tenant, ProductSaleStatus.Deleted, T0.AddSeconds(2)));
        // Even a NEWER Active (e.g. a stray re-publish) never resurrects a deleted product: ids are never reused.
        Assert.False(copy.Apply(Tenant, ProductSaleStatus.Active, T0.AddSeconds(10)));
        Assert.Equal(ProductSaleStatus.Deleted, copy.Status);
    }

    [Fact]
    public void An_older_publication_never_overwrites_a_newer_one()
    {
        var copy = Publication(Store, false);
        Assert.False(copy.Apply(Tenant, true, T0.AddSeconds(-1)));
        Assert.False(copy.Published);
        Assert.True(copy.Apply(Tenant, true, T0)); // a redelivery of the same state applies (idempotent)
        Assert.True(copy.Published);
    }

    [Theory]
    [InlineData(ProductUnavailableReason.Inactive, CartRefusal.ProductInactive)]
    [InlineData(ProductUnavailableReason.Deleted, CartRefusal.ProductDeleted)]
    [InlineData(ProductUnavailableReason.NotPublished, CartRefusal.ProductNotPublished)]
    public void Each_reason_has_its_own_cart_refusal_code(ProductUnavailableReason reason, CartRefusal refusal)
    {
        Assert.Equal(refusal, ProductSellability.CartRefusalFor(reason));
        Assert.Equal(StatusCodes.Status404NotFound, OrderingProblems.StatusFor(refusal));
    }

    [Fact]
    public void Reason_wire_values_are_stable() =>
        Assert.Equal([0, 1, 2, 3, 4, 5], Enum.GetValues<ProductUnavailableReason>().Select(r => (int)r));

    [Fact]
    public void ProductSaleStatus_wire_values_are_stable() =>
        Assert.Equal([1, 2, 3], Enum.GetValues<ProductSaleStatus>().Select(r => (int)r));

    [Fact]
    public void The_checkout_refusal_lists_every_unavailable_line_with_its_reason()
    {
        var lamp = new CartItem { ProductId = Product, Slug = "lamp", Title = "Lamp", Currency = "EUR", Quantity = 1 };
        var mugId = Guid.CreateVersion7();
        var mug = new CartItem { ProductId = mugId, VariantId = Guid.Empty, Slug = "mug", Title = "Mug", Currency = "EUR", Quantity = 2 };

        var result = CartSellability.Refused(
        [
            new CartSellability.UnavailableLine(lamp, ProductUnavailableReason.Deleted),
            new CartSellability.UnavailableLine(mug, ProductUnavailableReason.NotPublished),
        ]);

        Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
        Assert.Equal(28, result.ProblemDetails.Extensions["checkoutBlock"]);
        Assert.Equal("Lamp is no longer sold. Mug is not sold on this store. Remove it from your cart to check out.", result.ProblemDetails.Detail);
        var lines = Assert.IsAssignableFrom<IEnumerable<Dictionary<string, object?>>>(result.ProblemDetails.Extensions["unavailableLines"]).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal((object?)Product, lines[0]["productId"]);
        Assert.Equal((int)ProductUnavailableReason.Deleted, lines[0]["reason"]);
        Assert.Equal((object?)mugId, lines[1]["productId"]);
        Assert.Equal((int)ProductUnavailableReason.NotPublished, lines[1]["reason"]);
    }

    // ── audit F9: the catalogue price is in the line's currency, or there is none ──────────────────────────────

    private static CartSellability.Facts Facts(ProductCopy? product = null, ProductVariantCopy? variant = null) =>
        new(
            new Dictionary<Guid, ProductStatusCopy>(),
            [],
            product is null ? new Dictionary<Guid, ProductCopy>() : new Dictionary<Guid, ProductCopy> { [product.ProductId] = product },
            variant is null ? new Dictionary<Guid, ProductVariantCopy>() : new Dictionary<Guid, ProductVariantCopy> { [variant.VariantId] = variant });

    [Fact]
    public void A_variant_without_a_price_in_the_cart_currency_has_no_catalogue_price_never_its_base_price()
    {
        var variant = new ProductVariantCopy { VariantId = Guid.CreateVersion7(), ProductId = Product, Sku = "S", PriceMinor = 2_999, Currency = "AUD" };
        var product = new ProductCopy { ProductId = Product, Slug = "p", Title = "P", Currency = "AUD", MinPriceMinor = 2_999 };
        var line = new CartItem { ProductId = Product, VariantId = variant.VariantId, Slug = "p", Title = "P", Currency = "JPY", Quantity = 1 };

        // The old fallback charged 2999 (AUD cents) as 2999 JPY.
        Assert.Null(CartSellability.CatalogPrice(line, Facts(product, variant)));
        Assert.Equal(2_999, CartSellability.CatalogPrice(line.WithCurrency("AUD"), Facts(product, variant)));
    }

    [Fact]
    public void A_single_sku_product_uses_its_base_price_only_in_its_own_currency()
    {
        var product = new ProductCopy { ProductId = Product, Slug = "p", Title = "P", Currency = "EUR", MinPriceMinor = 1_500 };
        var eur = new CartItem { ProductId = Product, VariantId = Guid.Empty, Slug = "p", Title = "P", Currency = "EUR", Quantity = 1 };
        var usd = new CartItem { ProductId = Product, VariantId = Guid.Empty, Slug = "p", Title = "P", Currency = "USD", Quantity = 1 };

        Assert.Equal(1_500, CartSellability.CatalogPrice(eur, Facts(product)));
        Assert.Null(CartSellability.CatalogPrice(usd, Facts(product)));
    }

    [Fact]
    public void A_removed_variant_has_no_catalogue_price()
    {
        var product = new ProductCopy { ProductId = Product, Slug = "p", Title = "P", Currency = "EUR", MinPriceMinor = 1_500 };
        var line = new CartItem { ProductId = Product, VariantId = Guid.CreateVersion7(), Slug = "p", Title = "P", Currency = "EUR", Quantity = 1 };
        Assert.Null(CartSellability.CatalogPrice(line, Facts(product)));
    }

    // ── audit F10: the storefront discount in integers, the old double rounding's exact twin ──────────────────

    [Fact]
    public void The_integer_storefront_discount_matches_the_old_double_rounding_across_a_range()
    {
        var bpsValues = new[] { 1, 5, 25, 99, 100, 250, 333, 500, 1_000, 1_250, 3_333, 5_000, 6_667, 9_999, 10_000 };
        var rng = new Random(79);
        var subtotals = Enumerable.Range(0, 20_000).Select(i => (long)i)
            .Concat(Enumerable.Range(0, 5_000).Select(_ => rng.NextInt64(0, 100_000_000_000)))
            // Every product subtotal × bps stays below 2^53 here, where the old double was still exact.
            .Concat([123_456_789_012L, 5_000L, 15_000L, 25_000L]);
        foreach (var subtotal in subtotals)
        {
            foreach (var bps in bpsValues)
            {
                var old = (long)Math.Round(subtotal * bps / 10000.0, MidpointRounding.AwayFromZero);
                Assert.Equal(old, StorefrontDiscount.MinorFor(subtotal, bps));
            }
        }
    }

    [Theory]
    [InlineData(5_000L, 1, 1L)]     // 0.5 rounds half away from zero
    [InlineData(4_999L, 1, 0L)]
    [InlineData(15_000L, 1, 2L)]    // 1.5 → 2
    [InlineData(25_000L, 1, 3L)]    // 2.5 → 3 (away from zero, not banker's)
    [InlineData(10_000L, 10_000, 10_000L)]
    [InlineData(0L, 500, 0L)]
    [InlineData(1_000L, 0, 0L)]
    public void The_storefront_discount_rounds_half_away_from_zero(long subtotal, int bps, long expected) =>
        Assert.Equal(expected, StorefrontDiscount.MinorFor(subtotal, bps));
}

internal static class CartItemTestExtensions
{
    public static CartItem WithCurrency(this CartItem item, string currency) => new()
    {
        ProductId = item.ProductId,
        VariantId = item.VariantId,
        Slug = item.Slug,
        Title = item.Title,
        Currency = currency,
        Quantity = item.Quantity,
    };
}
