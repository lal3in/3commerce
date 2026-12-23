using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Contracts.Entity;
using ThreeCommerce.BuildingBlocks.Contracts.Reference;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// ADR-0100 (audit E7, messaging F6): the bus outbox delivers batches in parallel, so a projection can receive an older
/// "current truth" after a newer one — two edits seconds apart, or a retried first delivery landing after the second.
/// Every read model fed by such an event keeps the newer copy: each case delivers the two versions in BOTH orders
/// through the real broker, consumer outbox and Postgres (so the microsecond truncation of <c>timestamptz</c> is real),
/// and waits on the consumer's inbox row, so a dropped message is known to have been processed, not merely late.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class ReadModelVersioningTests(Phase3Fixture fixture)
{
    private static readonly Guid TenantId = new("00000000-0000-0000-0000-000000000001");

    // Sub-microsecond ticks on purpose: Postgres keeps whole microseconds, a Linux clock fills 100 ns.
    private static readonly DateTimeOffset T1 = new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);
    private static readonly DateTimeOffset T2 = T1.AddSeconds(2);
    private static readonly DateTimeOffset? StoredT2 = ProjectionVersion.Normalize(T2);

    private sealed record CheckoutResponseDto(Guid OrderId, long NetMinor, long GrossMinor, string Currency);

    private (IServiceProvider, Type) Ordering => (fixture.Ordering.Services, typeof(OrderingDbContext));

    private (IServiceProvider, Type) Payments => (fixture.Payments.Services, typeof(PaymentsDbContext));

    private (IServiceProvider, Type) Catalog => (fixture.Catalog.Services, typeof(CatalogDbContext));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_OfferChanged_never_overwrites_a_newer_one(bool newerFirst)
    {
        var offerId = Guid.CreateVersion7();
        var productId = Guid.CreateVersion7();
        await DeliverAsync(newerFirst,
            older: Offer(offerId, productId, active: true, priceMinor: 7_000, T1),
            newer: Offer(offerId, productId, active: false, priceMinor: 6_500, T2),
            Ordering);

        var copy = await OrderingAsync(db => db.OfferCopies.SingleAsync(o => o.OfferId == offerId));
        Assert.Equal((false, 6_500L, StoredT2), (copy.Active, copy.PriceMinor, copy.AsOf));
    }

    [Fact]
    public async Task An_undated_OfferChanged_applies_only_until_a_dated_one_has()
    {
        var offerId = Guid.CreateVersion7();
        var productId = Guid.CreateVersion7();

        // A publisher older than AsOf (rolling deploy): nothing is held yet, so it applies.
        await fixture.PublishAndAwaitConsumedAsync(Offer(offerId, productId, active: true, priceMinor: 1_000, asOf: null), Ordering);
        var copy = await OrderingAsync(db => db.OfferCopies.SingleAsync(o => o.OfferId == offerId));
        Assert.Equal((true, 1_000L, (DateTimeOffset?)null), (copy.Active, copy.PriceMinor, copy.AsOf));

        await fixture.PublishAndAwaitConsumedAsync(Offer(offerId, productId, active: false, priceMinor: 2_000, T1), Ordering);

        // Once a dated message has applied, an undated one counts as the oldest possible and is dropped.
        await fixture.PublishAndAwaitConsumedAsync(Offer(offerId, productId, active: true, priceMinor: 3_000, asOf: null), Ordering);
        copy = await OrderingAsync(db => db.OfferCopies.SingleAsync(o => o.OfferId == offerId));
        Assert.Equal((false, 2_000L, ProjectionVersion.Normalize(T1)), (copy.Active, copy.PriceMinor, copy.AsOf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_ProductUpserted_never_restores_old_prices(bool newerFirst)
    {
        var productId = Guid.CreateVersion7();
        var variantId = Guid.CreateVersion7();
        await DeliverAsync(newerFirst,
            older: Product(productId, variantId, priceMinor: 1_000, T1),
            newer: Product(productId, variantId, priceMinor: 2_000, T2),
            Ordering);

        var copy = await OrderingAsync(db => db.ProductCopies.Include(p => p.Variants).ThenInclude(v => v.Prices)
            .SingleAsync(p => p.ProductId == productId));
        Assert.Equal((2_000L, StoredT2), (copy.MinPriceMinor, copy.AsOf));
        var variant = Assert.Single(copy.Variants);
        Assert.Equal(2_000, variant.PriceMinor);
        Assert.Equal(2_000, Assert.Single(variant.Prices).PriceMinor);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_PromotionChanged_never_revives_a_deactivated_promotion(bool newerFirst)
    {
        var promotionId = Guid.CreateVersion7();
        await DeliverAsync(newerFirst,
            older: Promotion(promotionId, active: true, percentOff: 10, T1),
            newer: Promotion(promotionId, active: false, percentOff: 15, T2),
            Ordering);

        var copy = await OrderingAsync(db => db.PromotionCopies.SingleAsync(p => p.PromotionId == promotionId));
        Assert.Equal((false, 15, StoredT2), (copy.Active, copy.PercentOff, copy.AsOf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_SupplierApprovalChanged_never_reapproves_a_suspended_supplier_in_Ordering_or_Catalog(bool newerFirst)
    {
        _ = fixture.Catalog.Services; // start the lazy Catalog host so its queue is bound before anything is published
        var supplierId = Guid.CreateVersion7();
        await DeliverAsync(newerFirst,
            older: new SupplierApprovalChanged(TenantId, supplierId, Approved: true, AsOf: T1),
            newer: new SupplierApprovalChanged(TenantId, supplierId, Approved: false, AsOf: T2),
            Ordering, Catalog);

        var ordering = await OrderingAsync(db => db.SupplierApprovalCopies.SingleAsync(s => s.SupplierId == supplierId));
        Assert.Equal((false, StoredT2), (ordering.Approved, ordering.AsOf));
        var catalog = await CatalogAsync(db => db.SupplierApprovalCopies.SingleAsync(s => s.SupplierId == supplierId));
        Assert.Equal((false, StoredT2), (catalog.Approved, catalog.AsOf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_SupplierWarehouseChanged_never_restores_an_old_address(bool newerFirst)
    {
        var supplierId = Guid.CreateVersion7();
        await DeliverAsync(newerFirst,
            older: new SupplierWarehouseChanged(TenantId, supplierId, "Old Co", "1 Old St", null, "Berlin", null, "10115", "DE", T1),
            newer: new SupplierWarehouseChanged(TenantId, supplierId, "New Co", "2 New St", null, "Hamburg", null, "20095", "DE", T2),
            Ordering);

        var copy = await OrderingAsync(db => db.SupplierWarehouseCopies.SingleAsync(s => s.SupplierId == supplierId));
        Assert.Equal(("2 New St", "Hamburg", StoredT2), (copy.Line1, copy.City, copy.AsOf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_ProductTypeShippingPolicyChanged_never_decides_which_lines_ship(bool newerFirst)
    {
        var tenantId = Guid.CreateVersion7(); // a tenant of its own: the policy is per tenant
        await DeliverAsync(newerFirst,
            older: new ProductTypeShippingPolicyChanged(tenantId, "Physical,Bundle", T1),
            newer: new ProductTypeShippingPolicyChanged(tenantId, "Physical", T2),
            Ordering);

        var copy = await OrderingAsync(db => db.ProductTypeShippingPolicyCopies.SingleAsync(p => p.TenantId == tenantId));
        Assert.Equal(("Physical", StoredT2), (copy.RequiresShippingTypes, copy.AsOf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_StorefrontConfigChanged_never_brings_back_an_old_tax_rate_in_Ordering_or_Payments(bool newerFirst)
    {
        var storefrontId = Guid.CreateVersion7();
        await DeliverAsync(newerFirst,
            older: StorefrontConfig(storefrontId, taxBps: 1_000, T1),
            newer: StorefrontConfig(storefrontId, taxBps: 2_000, T2),
            Ordering, Payments);

        var tax = await OrderingAsync(db => db.StorefrontTaxCopies.SingleAsync(c => c.StorefrontId == storefrontId));
        Assert.Equal((2_000, StoredT2), (tax.TaxRateBasisPoints, tax.ConfigAsOf));
        using var scope = fixture.Payments.Services.CreateScope();
        var ledger = await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().StorefrontLedgerAccounts.AsNoTracking()
            .SingleAsync(a => a.StorefrontId == storefrontId);
        Assert.Equal((2_000, StoredT2), (ledger.TaxRateBasisPoints, ledger.ConfigAsOf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_CurrencyChanged_never_reenables_a_disabled_currency(bool newerFirst)
    {
        _ = fixture.Catalog.Services;
        var tenantId = Guid.CreateVersion7(); // the registry is per tenant
        await DeliverAsync(newerFirst,
            older: new CurrencyChanged(tenantId, "EUR", "Euro", "€", 2, Enabled: true, AsOf: T1),
            newer: new CurrencyChanged(tenantId, "EUR", "Euro", "€", 2, Enabled: false, AsOf: T2),
            Catalog);

        var row = await CatalogAsync(db => db.SupportedCurrencies.SingleAsync(c => c.TenantId == tenantId && c.Code == "EUR"));
        Assert.Equal((false, StoredT2), (row.Enabled, row.AsOf));
    }

    /// <summary>
    /// The audit's scenario end to end: an operator deactivates an offer, and the earlier "active" message — a retried
    /// first delivery — reaches Ordering after the deactivation. Checkout must keep charging the catalogue price; before
    /// ADR-0100 the late message re-activated the offer copy and checkout charged the withdrawn offer price again.
    /// </summary>
    [Fact]
    public async Task A_deactivated_offer_stays_inactive_when_its_earlier_activation_arrives_late()
    {
        const string currency = "RMV";
        var storefrontId = Guid.CreateVersion7();
        await fixture.PublishAndAwaitConsumedAsync(new StorefrontConfigChanged(
            storefrontId, TenantId, "Versioning Store", currency, 0, IsLive: true, Visibility: 4), Ordering);
        var productId = await fixture.SeedProductAsync(10_000, currency);
        var supplierId = Guid.CreateVersion7();
        await fixture.ApproveSupplierAsync(supplierId);
        var offerId = Guid.CreateVersion7();
        var activation = Offer(offerId, productId, active: true, priceMinor: 7_000, T1, currency, supplierId);

        // The offer is live: checkout charges its price (the control).
        await fixture.PublishAndAwaitConsumedAsync(activation, Ordering);
        Assert.Equal(7_000, (await CheckoutAsync(storefrontId, productId)).NetMinor);

        // The operator withdraws it; then the activation is delivered again, after the withdrawal.
        await fixture.PublishAndAwaitConsumedAsync(activation with { Active = false, AsOf = T2 }, Ordering);
        await fixture.PublishAndAwaitConsumedAsync(activation, Ordering);

        var copy = await OrderingAsync(db => db.OfferCopies.SingleAsync(o => o.OfferId == offerId));
        Assert.Equal((false, StoredT2), (copy.Active, copy.AsOf));
        var order = await CheckoutAsync(storefrontId, productId);
        Assert.Equal((10_000L, currency), (order.NetMinor, order.Currency));
    }

    private async Task DeliverAsync<T>(bool newerFirst, T older, T newer, params (IServiceProvider, Type)[] consumers)
        where T : class
    {
        foreach (var message in newerFirst ? new[] { newer, older } : [older, newer])
        {
            await fixture.PublishAndAwaitConsumedAsync(message, consumers);
        }
    }

    private async Task<TResult> OrderingAsync<TResult>(Func<OrderingDbContext, Task<TResult>> query)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        return await query(db);
    }

    private async Task<TResult> CatalogAsync<TResult>(Func<CatalogDbContext, Task<TResult>> query)
    {
        using var scope = fixture.Catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        return await query(db);
    }

    private async Task<CheckoutResponseDto> CheckoutAsync(Guid storefrontId, Guid productId)
    {
        using var client = fixture.Ordering.CreateClient();
        client.DefaultRequestHeaders.Add("X-3C-Storefront-Id", storefrontId.ToString());
        (await client.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        var response = await client.PostAsJsonAsync("/checkout", new
        {
            email = "versioning@example.com",
            shippingAddress = new { name = "V", line1 = "1 St", city = "Berlin", postcode = "10115", country = "DE" },
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;
    }

    private static OfferChanged Offer(
        Guid offerId, Guid productId, bool active, long priceMinor, DateTimeOffset? asOf, string currency = "EUR", Guid? supplierId = null) =>
        new(offerId, TenantId, productId, VariantId: null, supplierId ?? Guid.CreateVersion7(), SupplyCategory.Digital,
            FulfilmentType.DigitalDownload, PricingModel.OneTime, BillingPeriod.Once, Priority: 0, active,
            SupplierCostMinor: 1_000, Currency: currency, PriceMinor: priceMinor, AsOf: asOf);

    private static ProductUpserted Product(Guid productId, Guid variantId, long priceMinor, DateTimeOffset asOf) =>
        new(productId, $"p-{productId:N}", "Versioned", priceMinor, "EUR", null,
            [new ProductVariantUpserted(variantId, $"sku-{variantId:N}", priceMinor, "EUR", 5, [new VariantCurrencyPrice("EUR", priceMinor)])],
            AsOf: asOf);

    private static PromotionChanged Promotion(Guid promotionId, bool active, int percentOff, DateTimeOffset asOf) =>
        new(promotionId, TenantId, StorefrontId: null, "Versioned promo", "EUR", PromotionScopeKind.Storefront, ProductId: null,
            MinimumAmountMinor: 5_000, MinimumQuantity: 0, GrantsFreeShipping: false, percentOff, DiscountAmountMinor: 0,
            Combinable: true, active, AsOf: asOf);

    private static StorefrontConfigChanged StorefrontConfig(Guid storefrontId, int taxBps, DateTimeOffset asOf) =>
        new(storefrontId, TenantId, "Versioned Store", "EUR", taxBps, IsLive: true,
            ReceivableAccountCode: "1100", RevenueAccountCode: "4000", TaxAccountCode: "2200", Visibility: 4, AsOf: asOf);
}
