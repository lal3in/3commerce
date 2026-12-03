using System.Net;
using System.Net.Http.Json;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Shipping is charged from a quote Fulfillment RECORDED, never from a client amount (ADR-0071, audit F6/F20): checkout
/// sends the quote id, Ordering resolves it over the bus from Fulfillment and charges that record's amount — and only
/// when the quote was for this storefront, this ship-to, is unexpired and is in the cart's currency. With no quote the
/// charge is the cart currency's flat fallback, in that currency's own minor units.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class ShippingQuoteCheckoutTests(Phase3Fixture fixture)
{
    private sealed record CheckoutResponseDto(Guid OrderId, string ClientSecret, long NetMinor, long DiscountMinor, long ShippingMinor, long TaxMinor, long GrossMinor, string Currency);

    private sealed record RateDto(string Carrier, string Service, string ServiceName, long AmountMinor, string Currency, int EstimatedDays, Guid? QuoteId);

    private sealed record QuoteResponseDto(List<RateDto> Rates, DateTimeOffset ExpiresAt);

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
    public async Task A_rate_quoted_by_Fulfillment_is_charged_from_its_record_and_a_tampered_amount_is_ignored()
    {
        // The real path: Fulfillment's POST /shipping/quote records every rate and returns its quoteId. Asked in EUR,
        // the keyless Fake quotes in EUR (AU → DE, cross-border: 21.50).
        using var fulfillment = fixture.Fulfillment.CreateClient();
        var quote = await fulfillment.PostAsJsonAsync("/shipping/quote", new
        {
            tenantId = new Guid("00000000-0000-0000-0000-000000000001"),
            storefrontId = Phase3Fixture.DefaultStorefrontId,
            origin = new { name = "W", line1 = "1 Warehouse Way", city = "Sydney", postcode = "2000", country = "AU" },
            destination = Address(),
            parcel = new { weightGrams = 500, lengthMm = 200, widthMm = 150, heightMm = 100 },
            currency = "EUR",
        });
        quote.EnsureSuccessStatusCode();
        var rates = (await quote.Content.ReadFromJsonAsync<QuoteResponseDto>())!.Rates;
        Assert.All(rates, r => Assert.Equal("EUR", r.Currency));
        Assert.All(rates, r => Assert.NotNull(r.QuoteId));
        var standard = rates.Single(r => r.Service == "standard");
        Assert.Equal(2_150, standard.AmountMinor);

        using var shopper = await ShopperWithCartAsync();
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
        var quoteId = await fixture.SeedShippingQuoteAsync(100, "EUR", storefrontId: Guid.CreateVersion7());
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
        var quoteId = await fixture.SeedShippingQuoteAsync(100, "EUR", postcode: "10115");
        var response = await shopper.PostAsJsonAsync("/checkout", new { email = "buyer@example.com", shippingAddress = Address("80331"), selectedShippingQuoteId = quoteId });
        await ProblemAssert.CheckoutRefusedAsync(
            response, HttpStatusCode.BadRequest, 8,
            "The shipping address changed since the rate was quoted; refresh shipping options.");
    }

    [Fact]
    public async Task An_expired_quote_is_refused()
    {
        using var shopper = await ShopperWithCartAsync();
        var quoteId = await fixture.SeedShippingQuoteAsync(700, "EUR", expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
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
        var quoteId = await fixture.SeedShippingQuoteAsync(650, "AUD");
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
