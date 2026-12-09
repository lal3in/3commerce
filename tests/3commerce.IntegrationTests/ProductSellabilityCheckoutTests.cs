using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Contracts.Entity;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// ADR-0079 (audit money F8 / F9, security F-B, messaging F2), end to end through the real services: a product made,
/// published, deactivated, unpublished or deleted through Catalog's admin API reaches Ordering only as events
/// (<see cref="ProductStatusChanged"/>, <see cref="ProductPublicationChanged"/>, <see cref="OfferChanged"/>), and
/// Ordering then refuses it at add-to-cart AND at checkout — a line already in a cart included — with a problem code.
/// Before ADR-0079 Ordering never heard of any of it, so a hidden product stayed buyable by id.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class ProductSellabilityCheckoutTests(Phase3Fixture fixture) : IAsyncLifetime
{
    private static readonly Guid TenantId = new("00000000-0000-0000-0000-000000000001");

    private HttpClient _admin = null!;
    private Guid _categoryId;

    private sealed record CurrencyPriceDto(string Currency, long PriceMinor);
    private sealed record VariantDto(Guid? Id, string Sku, long PriceMinor, string? Currency, int StockQuantity, List<CurrencyPriceDto>? Prices = null,
        int? WeightGrams = 500, int? LengthMm = 200, int? WidthMm = 150, int? HeightMm = 100,
        int? PackageWeightGrams = 650, int? PackageLengthMm = 250, int? PackageWidthMm = 200, int? PackageHeightMm = 150);
    private sealed record EditorDto(Guid Id, string Slug, string Title);
    private sealed record StorefrontDto(Guid Id, string Name);
    private sealed record OfferDto(Guid Id, string Status);
    private sealed record SummaryLineDto(Guid ProductId, Guid? VariantId, string Title, int Reason);
    private sealed record CartSummaryDto(int CheckoutBlock = 0, string? CheckoutBlockedReason = null, List<SummaryLineDto>? UnavailableLines = null);
    private sealed record CheckoutResponseDto(Guid OrderId, long NetMinor);
    private sealed record Republished(Guid TenantId);

    private sealed record Product(Guid Id, Guid VariantId, string Sku, string Slug, string Title, long PriceMinor, string Currency, List<CurrencyPriceDto>? Prices);

    public async Task InitializeAsync()
    {
        // Touch the lazy Catalog host first so its consumer queues exist.
        _admin = fixture.Catalog.CreateClient();
        _admin.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(Guid.CreateVersion7(), Roles.Admin));

        using var scope = fixture.Catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        _categoryId = Guid.CreateVersion7();
        db.Categories.Add(new Category { Id = _categoryId, TenantId = TenantId, Slug = $"sell-{_categoryId:N}", Name = "Sellability" });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        _admin.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_published_active_product_is_sold()
    {
        var store = await StorefrontAsync("EUR");
        var product = await ProductAsync(2_000, "EUR", store);

        using var shopper = await ShopperWithCartAsync(store, product);
        var summary = await SummaryAsync(shopper, store);
        Assert.Equal(0, summary.CheckoutBlock);
        Assert.Null(summary.UnavailableLines);
        var response = await shopper.PostAsJsonAsync("/checkout", CheckoutBody(store));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task An_inactivated_product_is_refused_at_checkout_for_a_line_already_in_the_cart_and_at_add_to_cart()
    {
        var store = await StorefrontAsync("EUR");
        var product = await ProductAsync(2_000, "EUR", store);
        using var shopper = await ShopperWithCartAsync(store, product);

        await UpdateProductAsync(product, status: 2); // ProductStatus.Inactive
        await WaitAsync(async db => await db.ProductStatusCopies.AsNoTracking()
            .AnyAsync(s => s.ProductId == product.Id && s.Status == ProductSaleStatus.Inactive), "Inactive status");

        await AssertCheckoutRefusedAsync(shopper, store, product, reason: 1, "is not currently for sale");
        await AssertAddRefusedAsync(store, product, cartRefusal: 6);
    }

    [Fact]
    public async Task An_unpublished_product_is_refused_on_that_store_but_still_sold_where_it_is_published()
    {
        var here = await StorefrontAsync("EUR");
        var elsewhere = await StorefrontAsync("EUR");
        var product = await ProductAsync(2_000, "EUR", here, elsewhere);
        using var shopper = await ShopperWithCartAsync(here, product);

        (await _admin.PostAsync($"/admin/storefronts/{here}/products/{product.Id}/unpublish", null)).EnsureSuccessStatusCode();
        await WaitAsync(async db => await db.ProductPublicationCopies.AsNoTracking()
            .AnyAsync(p => p.ProductId == product.Id && p.StorefrontId == here && !p.Published), "Unpublished");

        await AssertCheckoutRefusedAsync(shopper, here, product, reason: 3, "is not sold on this store");
        await AssertAddRefusedAsync(here, product, cartRefusal: 7);

        using var other = await ShopperWithCartAsync(elsewhere, product);
        Assert.Equal(HttpStatusCode.Created, (await other.PostAsJsonAsync("/checkout", CheckoutBody(elsewhere))).StatusCode);
    }

    [Fact]
    public async Task A_product_never_published_on_a_store_cannot_be_added_there()
    {
        var published = await StorefrontAsync("EUR");
        var never = await StorefrontAsync("EUR");
        var product = await ProductAsync(2_000, "EUR", published);

        await AssertAddRefusedAsync(never, product, cartRefusal: 7);
    }

    [Fact]
    public async Task A_deleted_product_is_refused_and_its_offers_are_deactivated_everywhere()
    {
        var store = await StorefrontAsync("EUR");
        var product = await ProductAsync(2_000, "EUR", store);
        var supplierId = await ApprovedSupplierAsync();
        var offerId = await OfferAsync(product, supplierId, "EUR", priceMinor: 1_800);
        using var shopper = await ShopperWithCartAsync(store, product);

        (await _admin.DeleteAsync($"/admin/products/{product.Id}")).EnsureSuccessStatusCode();
        await WaitAsync(async db => await db.ProductStatusCopies.AsNoTracking()
            .AnyAsync(s => s.ProductId == product.Id && s.Status == ProductSaleStatus.Deleted), "Deleted status");
        // Offers have no FK to products: the delete deactivates them in Catalog, and Ordering's copy follows.
        await WaitAsync(async db => await db.OfferCopies.AsNoTracking().AnyAsync(o => o.OfferId == offerId && !o.Active), "Offer deactivated");
        using (var scope = fixture.Catalog.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            Assert.Equal(OfferStatus.Inactive, (await catalog.Offers.AsNoTracking().SingleAsync(o => o.Id == offerId)).Status);
        }

        await AssertCheckoutRefusedAsync(shopper, store, product, reason: 2, "is no longer sold");
        await AssertAddRefusedAsync(store, product, cartRefusal: 8);

        // A stray older "Active" (an overtaken update) never brings it back: Deleted is terminal.
        await fixture.PublishAsync(new ProductStatusChanged(TenantId, product.Id, ProductSaleStatus.Active, DateTimeOffset.UtcNow.AddDays(1)));
        await fixture.PublishAsync(new ProductPublicationChanged(TenantId, product.Id, store, true, DateTimeOffset.UtcNow.AddDays(1)));
        await WaitAsync(async db => await db.ProductPublicationCopies.AsNoTracking()
            .AnyAsync(p => p.ProductId == product.Id && p.StorefrontId == store && p.AsOf > DateTimeOffset.UtcNow), "late publication");
        await AssertAddRefusedAsync(store, product, cartRefusal: 8);
    }

    [Fact]
    public async Task A_line_that_lost_its_price_in_the_cart_currency_is_refused_not_charged_in_another_currency()
    {
        // Base price in AUD, sold in EUR through an explicit EUR price. The tenant then removes the EUR price: the old
        // checkout fell back to the product's base price (AUD cents) and charged that number as EUR.
        var store = await StorefrontAsync("EUR");
        var product = await ProductAsync(2_999, "AUD", [store], prices: [new CurrencyPriceDto("EUR", 1_900)]);
        using var shopper = await ShopperWithCartAsync(store, product);

        await UpdateProductAsync(product, prices: []);
        await WaitAsync(async db => await db.ProductVariantCopyPrices.AsNoTracking()
            .AllAsync(p => p.VariantId != product.VariantId), "EUR price removed");

        var summary = await SummaryAsync(shopper, store);
        Assert.Equal(29, summary.CheckoutBlock); // NotPricedInCurrency
        Assert.Equal(5, Assert.Single(summary.UnavailableLines!).Reason);

        var response = await shopper.PostAsJsonAsync("/checkout", CheckoutBody(store));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(29, problem.GetProperty("checkoutBlock").GetInt32());
        Assert.Contains("has no price in EUR", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(product.Id, Assert.Single(problem.GetProperty("unpricedLines").EnumerateArray()).GetProperty("productId").GetGuid());
    }

    [Fact]
    public async Task Republishing_product_facts_restores_copies_that_predate_them()
    {
        var store = await StorefrontAsync("EUR");
        var product = await ProductAsync(2_000, "EUR", store);

        // Ordering's copies as they were before ADR-0079: the product copy, but no status and no publication.
        using (var scope = fixture.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            await db.ProductStatusCopies.Where(s => s.ProductId == product.Id).ExecuteDeleteAsync();
            await db.ProductPublicationCopies.Where(p => p.ProductId == product.Id).ExecuteDeleteAsync();
        }

        await AssertAddRefusedAsync(store, product, cartRefusal: 6); // fail closed: status unknown

        // Asynchronous: 202 at once, the facts follow as a chain of batches (one outbox transaction each).
        var response = await _admin.PostAsync($"/admin/products/republish-facts?tenantId={TenantId}", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(TenantId, (await response.Content.ReadFromJsonAsync<Republished>())!.TenantId);

        await WaitAsync(async db => await db.ProductStatusCopies.AsNoTracking()
            .AnyAsync(s => s.ProductId == product.Id && s.Status == ProductSaleStatus.Active), "republished status");
        await WaitAsync(async db => await db.ProductPublicationCopies.AsNoTracking()
            .AnyAsync(p => p.ProductId == product.Id && p.StorefrontId == store && p.Published), "republished publication");
        using var shopper = await ShopperWithCartAsync(store, product);
        Assert.Equal(HttpStatusCode.Created, (await shopper.PostAsJsonAsync("/checkout", CheckoutBody(store))).StatusCode);
    }

    // ---- Assertions --------------------------------------------------------------------------------------

    private async Task AssertCheckoutRefusedAsync(HttpClient shopper, Guid storefrontId, Product product, int reason, string phrase)
    {
        // The cart preview flags it in checkout's own words, line by line, before the shopper pays.
        var summary = await SummaryAsync(shopper, storefrontId);
        Assert.Equal(28, summary.CheckoutBlock); // ProductUnavailable
        var line = Assert.Single(summary.UnavailableLines!);
        Assert.Equal(product.Id, line.ProductId);
        Assert.Equal(reason, line.Reason);

        var response = await shopper.PostAsJsonAsync("/checkout", CheckoutBody(storefrontId));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(28, problem.GetProperty("checkoutBlock").GetInt32());
        var detail = problem.GetProperty("detail").GetString()!;
        Assert.Contains(phrase, detail, StringComparison.Ordinal);
        Assert.Equal(summary.CheckoutBlockedReason, detail); // one rule, one wording
        var unavailable = Assert.Single(problem.GetProperty("unavailableLines").EnumerateArray());
        Assert.Equal(product.Id, unavailable.GetProperty("productId").GetGuid());
        Assert.Equal(reason, unavailable.GetProperty("reason").GetInt32());

        // Nothing was booked: no attempt for this shopper's cart.
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        Assert.False(await db.CheckoutAttemptLines.AsNoTracking().AnyAsync(l => l.ProductId == product.Id));
    }

    private async Task AssertAddRefusedAsync(Guid storefrontId, Product product, int cartRefusal)
    {
        using var shopper = fixture.Ordering.CreateClient();
        shopper.DefaultRequestHeaders.Add("X-3C-Storefront-Id", storefrontId.ToString());
        var response = await shopper.PostAsJsonAsync("/cart/items", new { productId = product.Id, variantId = product.VariantId, quantity = 1, currency = "EUR" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(cartRefusal, problem.GetProperty("cartRefusal").GetInt32());
    }

    private static async Task<CartSummaryDto> SummaryAsync(HttpClient shopper, Guid storefrontId) =>
        (await shopper.GetFromJsonAsync<CartSummaryDto>($"/cart/summary?storefrontId={storefrontId}"))!;

    private async Task<HttpClient> ShopperWithCartAsync(Guid storefrontId, Product product)
    {
        var shopper = fixture.Ordering.CreateClient();
        shopper.DefaultRequestHeaders.Add("X-3C-Storefront-Id", storefrontId.ToString());
        (await shopper.PostAsJsonAsync("/cart/items", new { productId = product.Id, variantId = product.VariantId, quantity = 1, currency = "EUR" }))
            .EnsureSuccessStatusCode();
        return shopper;
    }

    private static object CheckoutBody(Guid storefrontId) => new
    {
        email = "sellability@example.com",
        storefrontId,
        shippingAddress = new { name = "S", line1 = "1 St", city = "Berlin", postcode = "10115", country = "DE" },
    };

    // ---- Setup through the real services ------------------------------------------------------------------

    private async Task<Guid> StorefrontAsync(string currency)
    {
        var response = await _admin.PostAsJsonAsync("/admin/storefronts", new
        {
            tenantId = TenantId,
            name = $"Sell-{Guid.NewGuid():N}"[..20],
            visibility = 1,
            currency,
        });
        response.EnsureSuccessStatusCode();
        var id = (await response.Content.ReadFromJsonAsync<StorefrontDto>())!.Id;

        await WaitAsync(async db => await db.StorefrontTaxCopies.AsNoTracking().AnyAsync(c => c.StorefrontId == id), $"Storefront {id} (draft)");
        // Stands in for an activated, public store. Dated ahead (ADR-0083 AsOf) so republish-facts, which re-sends the real
        // Draft/Private Catalog row's config, is an older snapshot and can't close the store again.
        await fixture.PublishAsync(new StorefrontConfigChanged(id, TenantId, "Sellability", currency, 0, IsLive: true, TaxInclusive: false, DiscountBps: 0,
            Visibility: 4, AsOf: DateTimeOffset.UtcNow.AddYears(1)));
        await WaitAsync(async db => await db.StorefrontTaxCopies.AsNoTracking().AnyAsync(c => c.StorefrontId == id && c.IsLive), $"Storefront {id} (live)");
        return id;
    }

    private Task<Product> ProductAsync(long priceMinor, string currency, params Guid[] storefronts) =>
        ProductAsync(priceMinor, currency, storefronts, prices: null);

    /// <summary>A physical product made through Catalog's admin API and published on each storefront; returns once
    /// Ordering holds its copy, its Active status and each publication — all delivered as events.</summary>
    private async Task<Product> ProductAsync(long priceMinor, string currency, Guid[] storefronts, List<CurrencyPriceDto>? prices)
    {
        var slug = $"sell-p-{Guid.NewGuid():N}";
        const string title = "Sellability Product";
        var sku = $"SEL-{Guid.NewGuid():N}"[..12];
        var create = await _admin.PostAsJsonAsync("/admin/products", new
        {
            slug,
            title,
            brand = "Acme",
            description = "x",
            categoryId = _categoryId,
            attributes = new Dictionary<string, string>(),
            imageUrls = new[] { "https://example.test/img.png" },
            variants = new[] { new VariantDto(null, sku, priceMinor, currency, 5, prices) },
        });
        create.EnsureSuccessStatusCode();
        var productId = (await create.Content.ReadFromJsonAsync<EditorDto>())!.Id;

        foreach (var storefrontId in storefronts)
        {
            (await _admin.PostAsJsonAsync($"/admin/storefronts/{storefrontId}/products",
                new { productId, fulfillmentSource = 2, countryOfOrigin = "AU" })).EnsureSuccessStatusCode();
            (await _admin.PostAsync($"/admin/storefronts/{storefrontId}/products/{productId}/publish", null)).EnsureSuccessStatusCode();
        }

        Guid variantId;
        using (var scope = fixture.Catalog.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            variantId = await catalog.Variants.AsNoTracking().Where(v => v.ProductId == productId).Select(v => v.Id).SingleAsync();
        }

        await WaitAsync(async db => await db.ProductCopies.AsNoTracking().Include(p => p.Variants)
            .AnyAsync(p => p.ProductId == productId && p.Variants.Any(v => v.VariantId == variantId)), $"Product {productId}");
        await WaitAsync(async db => await db.ProductStatusCopies.AsNoTracking()
            .AnyAsync(s => s.ProductId == productId && s.Status == ProductSaleStatus.Active), $"Product {productId} status");
        foreach (var storefrontId in storefronts)
        {
            await WaitAsync(async db => await db.ProductPublicationCopies.AsNoTracking()
                .AnyAsync(p => p.ProductId == productId && p.StorefrontId == storefrontId && p.Published), $"Product {productId} on {storefrontId}");
        }

        return new Product(productId, variantId, sku, slug, title, priceMinor, currency, prices);
    }

    /// <summary>Re-saves the product through Catalog's editor (PUT) with a new status and/or per-currency prices.</summary>
    private async Task UpdateProductAsync(Product product, int? status = null, List<CurrencyPriceDto>? prices = null)
    {
        var response = await _admin.PutAsJsonAsync($"/admin/products/{product.Id}", new
        {
            slug = product.Slug,
            title = product.Title,
            brand = "Acme",
            description = "x",
            categoryId = _categoryId,
            attributes = new Dictionary<string, string>(),
            imageUrls = new[] { "https://example.test/img.png" },
            variants = new[] { new VariantDto(product.VariantId, product.Sku, product.PriceMinor, product.Currency, 5, prices ?? product.Prices) },
            status,
        });
        Assert.True(response.IsSuccessStatusCode, $"PUT product -> {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<Guid> ApprovedSupplierAsync()
    {
        var supplierId = Guid.CreateVersion7();
        await fixture.PublishAsync(new SupplierApprovalChanged(TenantId, supplierId, true));
        await WaitAsync(async db => await db.SupplierApprovalCopies.AsNoTracking()
            .AnyAsync(s => s.SupplierId == supplierId && s.Approved), $"Ordering approval {supplierId}");
        return supplierId;
    }

    private async Task<Guid> OfferAsync(Product product, Guid supplierId, string currency, long priceMinor)
    {
        var response = await _admin.PostAsJsonAsync("/admin/offers", new
        {
            tenantId = TenantId,
            productId = product.Id,
            variantId = (Guid?)null,
            supplierId,
            supplyCategory = SupplyCategory.Physical,
            fulfilmentType = FulfilmentType.Dropship,
            priceMinor,
            currency,
            priority = 0,
        });
        response.EnsureSuccessStatusCode();
        var offerId = (await response.Content.ReadFromJsonAsync<OfferDto>())!.Id;
        await WaitAsync(async db => await db.OfferCopies.AsNoTracking().AnyAsync(o => o.OfferId == offerId && o.Active), $"OfferCopy {offerId}");
        return offerId;
    }

    private Task WaitAsync(Func<OrderingDbContext, Task<bool>> settled, string what) =>
        Eventually.UntilAsync(
            async () =>
            {
                using var scope = fixture.Ordering.Services.CreateScope();
                return await settled(scope.ServiceProvider.GetRequiredService<OrderingDbContext>());
            },
            () => new TimeoutException($"{what} did not project into Ordering."));
}
