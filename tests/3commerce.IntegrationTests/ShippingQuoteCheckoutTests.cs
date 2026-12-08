using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Shipping is charged from a quote Fulfillment RECORDED, never from a client amount (ADR-0071, audit F6/F20): checkout
/// sends the quote id, Ordering resolves it over the bus from Fulfillment and charges that record's amount — and only
/// when the quote was for this storefront, this ship-to and THIS cart's contents (ADR-0080), is unexpired and is in the
/// cart's currency. The quote's parcels and origins are built from the cart on the server (ADR-0080), never sent by the
/// client. With no quote the charge is the cart currency's flat fallback, in that currency's own minor units.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class ShippingQuoteCheckoutTests(Phase3Fixture fixture)
{
    private sealed record CheckoutResponseDto(Guid OrderId, string ClientSecret, long NetMinor, long DiscountMinor, long ShippingMinor, long TaxMinor, long GrossMinor, string Currency);

    private sealed record RateDto(string Carrier, string Service, string ServiceName, long AmountMinor, string Currency, int EstimatedDays, Guid QuoteId);

    private sealed record ShipmentDto(string OriginCountry, string OriginPostcode, int WeightGrams, int LengthMm, int WidthMm, int HeightMm);

    private sealed record CartQuoteDto(List<RateDto> Rates, DateTimeOffset? ExpiresAt, bool RequiresShipping, List<ShipmentDto> Shipments);

    private sealed record EstimateRateDto(string Service, long AmountMinor, Guid? QuoteId);

    private sealed record EstimateResponseDto(List<EstimateRateDto> Rates);

    /// <summary>
    /// <c>POST /cart/shipping-quotes</c> for the shopper's cart (ADR-0080) — Ordering builds the parcels, Fulfillment
    /// quotes and records them. Starts the lazy Fulfillment host first: the request is answered over the bus.
    /// </summary>
    private async Task<CartQuoteDto> QuoteCartAsync(HttpClient shopper, object? body = null)
    {
        _ = fixture.Fulfillment.Services;
        var response = await shopper.PostAsJsonAsync("/cart/shipping-quotes", body ?? new { destination = Address() });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CartQuoteDto>())!;
    }

    /// <summary>
    /// A product with one EUR variant whose shipping unit is <paramref name="weightGrams"/> and the given sides, sold by an
    /// approved supplier's Warehouse offer; the supplier's warehouse is <paramref name="warehouse"/> (Entity's projection).
    /// </summary>
    private async Task<(Guid ProductId, Guid VariantId)> SeedWarehouseProductAsync(
        int weightGrams, int lengthMm, int widthMm, int heightMm, (string City, string Postcode, string Country) warehouse)
    {
        var productId = await fixture.SeedProductAsync(10_000);
        var variantId = Guid.CreateVersion7();
        var supplierId = Guid.CreateVersion7();
        using (var scope = fixture.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            db.ProductVariantCopies.Add(new ProductVariantCopy
            {
                VariantId = variantId,
                ProductId = productId,
                Sku = $"SKU-{variantId:N}",
                PriceMinor = 10_000,
                Currency = "EUR",
                StockQuantity = 100,
                ShipWeightGrams = weightGrams,
                ShipLengthMm = lengthMm,
                ShipWidthMm = widthMm,
                ShipHeightMm = heightMm,
            });
            db.SupplierWarehouseCopies.Add(new SupplierWarehouseCopy
            {
                SupplierId = supplierId,
                TenantId = new Guid("00000000-0000-0000-0000-000000000001"),
                Name = "Supplier DC",
                Line1 = "1 Hafenstrasse",
                City = warehouse.City,
                Postcode = warehouse.Postcode,
                CountryCode = warehouse.Country,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await fixture.ApproveSupplierAsync(supplierId);
        await fixture.PublishOfferAsync(productId, supplierId, "EUR", supplierCostMinor: 1, priority: 0, fulfilmentType: FulfilmentType.Warehouse);
        return (productId, variantId);
    }

    private static object Address(string postcode = "10115") =>
        new { name = "B", line1 = "1 St", city = "Berlin", postcode, country = "DE" };

    private async Task<HttpClient> ShopperWithCartAsync(long priceMinor = 10_000, string currency = "EUR")
    {
        var productId = await fixture.SeedProductAsync(priceMinor, currency);
        var shopper = fixture.Ordering.CreateClient();
        // The fixture's default store sells EUR; another currency needs its own live store (ADR-0072: no "no copy" path).
        if (currency != "EUR")
        {
            shopper.DefaultRequestHeaders.Add("X-3C-Storefront-Id", (await fixture.SeedStorefrontAsync(currency)).ToString());
        }

        (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        return shopper;
    }

    [Fact]
    public async Task A_rate_quoted_for_the_cart_is_charged_from_its_record_and_a_tampered_amount_is_ignored()
    {
        // The real path (ADR-0080): Ordering builds the parcel from the cart and Fulfillment records every rate. An
        // offerless line with no shipping dimensions ships from the default origin (Sydney) as the default 500 g parcel;
        // asked in EUR, the keyless Fake quotes AU → DE (cross-border) at 21.50.
        using var shopper = await ShopperWithCartAsync();
        var quoted = await QuoteCartAsync(shopper);
        Assert.True(quoted.RequiresShipping);
        Assert.All(quoted.Rates, r => Assert.Equal("EUR", r.Currency));
        var standard = quoted.Rates.Single(r => r.Service == "standard");
        Assert.Equal(2_150, standard.AmountMinor);

        var response = await shopper.PostAsJsonAsync("/checkout", new
        {
            email = "buyer@example.com",
            shippingAddress = Address(),
            selectedShippingQuoteId = standard.QuoteId,
            // A tampered client amount next to the quote is never charged.
            selectedShippingAmountMinor = 1,
        });
        response.EnsureSuccessStatusCode();
        var order = (await response.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;

        Assert.Equal(2_150, order.ShippingMinor);
        Assert.Equal(12_150, order.GrossMinor);
    }

    [Fact]
    public async Task A_client_sent_origin_and_parcel_are_ignored()
    {
        // The A1 residual: a crafted request naming a next-door origin and a 1 g parcel used to buy the cheapest real
        // rate. The cart endpoint takes no origin and no parcel — they are not even read — so the quote is the same.
        using var shopper = await ShopperWithCartAsync();
        var honest = await QuoteCartAsync(shopper);
        var crafted = await QuoteCartAsync(shopper, new
        {
            destination = Address(),
            origin = new { name = "Next door", line1 = "2 St", city = "Berlin", postcode = "10115", country = "DE" },
            parcel = new { weightGrams = 1, lengthMm = 1, widthMm = 1, heightMm = 1 },
        });

        Assert.Equal(
            honest.Rates.Select(r => (r.Service, r.AmountMinor)),
            crafted.Rates.Select(r => (r.Service, r.AmountMinor)));
        var shipment = Assert.Single(crafted.Shipments);
        Assert.Equal(("AU", "2000", 500), (shipment.OriginCountry, shipment.OriginPostcode, shipment.WeightGrams));

        // The Fulfillment endpoint that still takes a client parcel is an estimate only: it records nothing, so a rate
        // it returns can never be selected at checkout.
        using var fulfillment = fixture.Fulfillment.CreateClient();
        var estimate = await fulfillment.PostAsJsonAsync("/shipping/quote", new
        {
            tenantId = new Guid("00000000-0000-0000-0000-000000000001"),
            storefrontId = Phase3Fixture.DefaultStorefrontId,
            origin = new { name = "Next door", line1 = "2 St", city = "Berlin", postcode = "10115", country = "DE" },
            destination = Address(),
            parcel = new { weightGrams = 1, lengthMm = 1, widthMm = 1, heightMm = 1 },
            currency = "EUR",
        });
        estimate.EnsureSuccessStatusCode();
        var estimated = (await estimate.Content.ReadFromJsonAsync<EstimateResponseDto>())!.Rates;
        Assert.NotEmpty(estimated);
        Assert.All(estimated, r => Assert.Null(r.QuoteId));
    }

    [Fact]
    public async Task The_parcel_is_built_from_the_cart_and_leaves_from_the_supplier_warehouse()
    {
        // 3 units of a variant whose shipping unit is 1.2 kg, 300 × 200 × 100 mm, sold by a Warehouse offer of a supplier
        // whose warehouse is in Hamburg: one parcel of 3.6 kg, 300 × 200 mm base stacked to 300 mm (3 × 6 L = 18 L),
        // from Hamburg. Domestic DE → DE on the Fake: 5.00 + 7 × 1.50 = 15.50.
        var (productId, variantId) = await SeedWarehouseProductAsync(weightGrams: 1_200, 300, 200, 100, warehouse: ("Hamburg", "20095", "DE"));
        using var shopper = fixture.Ordering.CreateClient();
        (await shopper.PostAsJsonAsync("/cart/items", new { productId, variantId, quantity = 3 })).EnsureSuccessStatusCode();

        var quoted = await QuoteCartAsync(shopper);
        var shipment = Assert.Single(quoted.Shipments);
        Assert.Equal(new ShipmentDto("DE", "20095", 3_600, 300, 200, 300), shipment);
        Assert.Equal(1_550, quoted.Rates.Single(r => r.Service == "standard").AmountMinor);

        // The quote is recorded with the parcels' total weight and the cart's signature.
        using var scope = fixture.Fulfillment.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ThreeCommerce.Fulfillment.Infrastructure.FulfillmentDbContext>();
        var recorded = await db.ShippingQuotes.AsNoTracking().SingleAsync(q => q.Id == quoted.Rates[0].QuoteId);
        Assert.Equal(3_600, recorded.ParcelWeightGrams);
        Assert.Equal(await Phase3Fixture.CartSignatureAsync(shopper), recorded.CartSignature);
    }

    [Fact]
    public async Task A_cart_shipping_from_two_origins_pays_both_quotes()
    {
        // One origin per supplier warehouse, plus the default origin for an offerless line: each is packed and quoted on
        // its own, and a service is offered at the SUM of its origins' rates (ADR-0080).
        var (productId, variantId) = await SeedWarehouseProductAsync(weightGrams: 1_200, 300, 200, 100, warehouse: ("Hamburg", "20095", "DE"));
        var offerless = await fixture.SeedProductAsync(5_000);
        using var shopper = fixture.Ordering.CreateClient();
        (await shopper.PostAsJsonAsync("/cart/items", new { productId, variantId, quantity = 3 })).EnsureSuccessStatusCode();
        (await shopper.PostAsJsonAsync("/cart/items", new { productId = offerless, quantity = 1 })).EnsureSuccessStatusCode();

        var quoted = await QuoteCartAsync(shopper);
        Assert.Equal(2, quoted.Shipments.Count);
        Assert.Contains(quoted.Shipments, s => s.OriginCountry == "AU" && s.WeightGrams == 500);
        Assert.Contains(quoted.Shipments, s => s.OriginCountry == "DE" && s.WeightGrams == 3_600);
        Assert.Equal(1_550 + 2_150, quoted.Rates.Single(r => r.Service == "standard").AmountMinor);
        Assert.Equal(2_350 + 2_950, quoted.Rates.Single(r => r.Service == "express").AmountMinor);
    }

    [Fact]
    public async Task A_quote_taken_before_the_cart_changed_is_refused()
    {
        // Quoted for one unit, then a second unit added: the quote priced a lighter parcel than the order ships.
        var productId = await fixture.SeedProductAsync(10_000);
        using var shopper = fixture.Ordering.CreateClient();
        (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        var standard = (await QuoteCartAsync(shopper)).Rates.Single(r => r.Service == "standard");

        (await shopper.PutAsJsonAsync($"/cart/items/{productId}", new { quantity = 2 })).EnsureSuccessStatusCode();
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address(), selectedShippingQuoteId = standard.QuoteId });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 30, // ShippingQuoteCartChanged
            "Your cart changed since shipping was quoted; get shipping rates again.");

        // Re-quoting the changed cart prices it again, and that quote is charged.
        var requoted = (await QuoteCartAsync(shopper)).Rates.Single(r => r.Service == "standard");
        var retry = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address(), selectedShippingQuoteId = requoted.QuoteId });
        retry.EnsureSuccessStatusCode();
        Assert.Equal(requoted.AmountMinor, (await retry.Content.ReadFromJsonAsync<CheckoutResponseDto>())!.ShippingMinor);
    }

    [Fact]
    public async Task A_quote_recorded_without_a_cart_is_refused()
    {
        using var shopper = await ShopperWithCartAsync();
        var quoteId = await fixture.SeedShippingQuoteAsync(100, "EUR");
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address(), selectedShippingQuoteId = quoteId });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 30,
            "Your cart changed since shipping was quoted; get shipping rates again.");
    }

    [Fact]
    public async Task A_client_shipping_amount_without_a_quote_is_refused()
    {
        using var shopper = await ShopperWithCartAsync();
        var response = await shopper.PostAsJsonAsync("/checkout", new
        {
            email = "buyer@example.com",
            shippingAddress = Address(),
            selectedShippingService = "standard",
            selectedShippingAmountMinor = 0,
            selectedShippingExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 8, // InvalidShippingSelection
            "A shipping amount is not accepted; select a quoted shipping rate (selectedShippingQuoteId).");
    }

    [Fact]
    public async Task An_unknown_quote_is_refused()
    {
        using var shopper = await ShopperWithCartAsync();
        var response = await shopper.PostAsJsonAsync("/checkout", new
        {
            email = "buyer@example.com",
            shippingAddress = Address(),
            selectedShippingQuoteId = Guid.CreateVersion7(),
        });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 8,
            "The selected shipping rate is not known for this storefront; refresh shipping options.");
    }

    [Fact]
    public async Task A_quote_asked_for_another_storefront_is_refused()
    {
        using var shopper = await ShopperWithCartAsync();
        var quoteId = await fixture.SeedShippingQuoteAsync(100, "EUR", storefrontId: Guid.CreateVersion7(), cartOf: shopper);
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address(), selectedShippingQuoteId = quoteId });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 8,
            "The selected shipping rate is not known for this storefront; refresh shipping options.");
    }

    [Fact]
    public async Task A_quote_for_another_destination_is_refused()
    {
        // Quoted to a cheap postcode, then checked out to another one: the destination is what was priced.
        using var shopper = await ShopperWithCartAsync();
        var quoteId = await fixture.SeedShippingQuoteAsync(100, "EUR", postcode: "10115", cartOf: shopper);
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address("80331"), selectedShippingQuoteId = quoteId });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 8,
            "The shipping address changed since the rate was quoted; refresh shipping options.");
    }

    [Fact]
    public async Task An_expired_quote_is_refused()
    {
        using var shopper = await ShopperWithCartAsync();
        var quoteId = await fixture.SeedShippingQuoteAsync(700, "EUR", expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1), cartOf: shopper);
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address(), selectedShippingQuoteId = quoteId });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 9, // ShippingQuoteExpired
            "Selected shipping quote has expired; refresh shipping options.");
    }

    [Fact]
    public async Task A_quote_in_another_currency_is_refused_never_converted()
    {
        // The F20 shape: an AUD carrier rate on a EUR cart used to be charged as EUR minor units.
        using var shopper = await ShopperWithCartAsync();
        var quoteId = await fixture.SeedShippingQuoteAsync(650, "AUD", cartOf: shopper);
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address(), selectedShippingQuoteId = quoteId });
        var body = await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 18, // ShippingQuoteCurrencyMismatch
            "The selected shipping rate is in AUD, but this order is in EUR; choose a rate in EUR.");
        Assert.Equal("The selected shipping rate is in another currency.", body.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("EUR", 10_000, 499)]   // 4.99 EUR
    [InlineData("JPY", 10_000, 500)]   // ¥500 — never ¥499
    [InlineData("KWD", 10_000, 1_500)] // KD 1.500 — never 0.499 KWD
    public async Task With_no_quote_the_flat_fallback_is_per_currency_and_exponent_aware(string currency, long priceMinor, long expectedShippingMinor)
    {
        using var shopper = await ShopperWithCartAsync(priceMinor, currency);
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address() });
        response.EnsureSuccessStatusCode();
        var order = (await response.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;

        Assert.Equal(currency, order.Currency);
        Assert.Equal(expectedShippingMinor, order.ShippingMinor);
        Assert.Equal(priceMinor + expectedShippingMinor, order.GrossMinor);
    }

    [Fact]
    public async Task A_shippable_cart_in_a_currency_without_a_fallback_needs_a_quoted_rate()
    {
        using var shopper = await ShopperWithCartAsync(10_000, "QXF");
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address() });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 20, // ShippingRateRequired
            "Select a shipping rate: there is no standard shipping charge in QXF.");
    }
}
