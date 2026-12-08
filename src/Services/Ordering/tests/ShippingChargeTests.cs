using Microsoft.Extensions.Configuration;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Tests;

/// <summary>
/// Where checkout's shipping charge comes from (ADR-0071, audit F6/F20): a recorded Fulfillment quote that fits the
/// order, or the cart currency's flat fallback in that currency's own minor units — never a client amount.
/// </summary>
public class ShippingChargeTests
{
    private static readonly Guid Store = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid Product = Guid.CreateVersion7();

    /// <summary>The cart the tests check out: one product, two units (ADR-0080 cart signature).</summary>
    private static readonly string Cart = ShippingCartSignature.Of([(Product, (Guid?)null, 2)]);

    private static ShippingQuoteResolution Quote(
        long amountMinor = 650, string currency = "EUR", Guid? storefrontId = null, string country = "DE", string postcode = "10115",
        DateTimeOffset? expiresAt = null, bool found = true, string? cartSignature = "cart") =>
        new(Guid.CreateVersion7(), found, storefrontId ?? Store, "Fake", "standard", "Fake Standard", amountMinor, currency,
            country, postcode, expiresAt ?? Now.AddMinutes(30), cartSignature == "cart" ? Cart : cartSignature);

    [Theory]
    [InlineData("AUD", 499L)]
    [InlineData("usd", 499L)]
    [InlineData("EUR", 499L)]
    [InlineData("JPY", 500L)]   // ¥500 — a 0-decimal currency is never ¥499
    [InlineData("KWD", 1_500L)] // KD 1.500 — a 3-decimal currency is never 0.499 KWD
    [InlineData("CNY", 3_500L)] // ¥35.00 — never ¥4.99
    public void The_flat_fallback_is_per_currency_in_its_own_minor_units(string currency, long expected) =>
        Assert.Equal(expected, ShippingCharge.FlatFallbackMinor(currency));

    [Fact]
    public void A_currency_without_a_configured_fallback_has_none() =>
        Assert.Null(ShippingCharge.FlatFallbackMinor("NZD"));

    [Fact]
    public void A_configured_fallback_is_in_major_units_and_wins_over_the_built_in_one()
    {
        var overrides = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase) { ["JPY"] = 800m, ["NZD"] = 6.5m };

        Assert.Equal(800, ShippingCharge.FlatFallbackMinor("JPY", overrides));
        Assert.Equal(650, ShippingCharge.FlatFallbackMinor("nzd", overrides));
        Assert.Equal(499, ShippingCharge.FlatFallbackMinor("EUR", overrides));
    }

    [Fact]
    public void A_currency_can_be_switched_off_and_the_opt_in_default_covers_only_unlisted_currencies()
    {
        var overrides = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase)
        {
            [ShippingCharge.DefaultKey] = 4.99m,
            ["KWD"] = null, // "off": this store charges carrier quotes only
        };

        Assert.Null(ShippingCharge.FlatFallbackMinor("KWD", overrides));
        Assert.Equal(500, ShippingCharge.FlatFallbackMinor("JPY", overrides)); // the built-in entry wins over Default
        Assert.Equal(499, ShippingCharge.FlatFallbackMinor("NZD", overrides)); // 4.99 in NZD's own exponent
        Assert.Equal(5, ShippingCharge.FlatFallbackMinor("KRW", overrides));   // ...and in KRW's (0 decimals)
    }

    [Fact]
    public void Configuration_parses_major_units_off_and_ignores_garbage()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Shipping:FlatFallback:jpy"] = "800",
                ["Shipping:FlatFallback:KWD"] = "off",
                ["Shipping:FlatFallback:default"] = "4.99",
                ["Shipping:FlatFallback:EUR"] = "-1",
                ["Shipping:FlatFallback:USD"] = "free",
            })
            .Build();

        Assert.Equal(800, Api.Endpoints.CheckoutEndpoints.FlatShippingMinorFor("JPY", config));
        Assert.Null(Api.Endpoints.CheckoutEndpoints.FlatShippingMinorFor("KWD", config));
        Assert.Equal(499, Api.Endpoints.CheckoutEndpoints.FlatShippingMinorFor("EUR", config)); // negative ignored
        Assert.Equal(499, Api.Endpoints.CheckoutEndpoints.FlatShippingMinorFor("USD", config)); // garbage ignored
        Assert.Equal(1_499, Api.Endpoints.CheckoutEndpoints.FlatShippingMinorFor("CHF", new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Shipping:FlatFallback:Default"] = "14.99" }).Build()));
    }

    [Fact]
    public void A_fitting_quote_is_accepted()
    {
        var (block, detail) = ShippingCharge.JudgeQuote(Quote(postcode: "10 115"), Store, "eur", "de", "10115", Cart, Now);
        Assert.Equal(CheckoutBlock.None, block);
        Assert.Null(detail);
    }

    [Fact]
    public void An_unknown_quote_or_one_for_another_storefront_is_an_invalid_selection()
    {
        Assert.Equal(CheckoutBlock.InvalidShippingSelection, ShippingCharge.JudgeQuote(Quote(found: false), Store, "EUR", "DE", "10115", Cart, Now).Block);
        Assert.Equal(CheckoutBlock.InvalidShippingSelection, ShippingCharge.JudgeQuote(Quote(storefrontId: Guid.CreateVersion7()), Store, "EUR", "DE", "10115", Cart, Now).Block);
    }

    [Fact]
    public void A_quote_for_another_destination_is_an_invalid_selection()
    {
        Assert.Equal(CheckoutBlock.InvalidShippingSelection, ShippingCharge.JudgeQuote(Quote(), Store, "EUR", "AT", "10115", Cart, Now).Block);
        Assert.Equal(CheckoutBlock.InvalidShippingSelection, ShippingCharge.JudgeQuote(Quote(), Store, "EUR", "DE", "80331", Cart, Now).Block);
    }

    [Fact]
    public void An_expired_quote_is_refused_as_expired()
    {
        var (block, _) = ShippingCharge.JudgeQuote(Quote(expiresAt: Now), Store, "EUR", "DE", "10115", Cart, Now);
        Assert.Equal(CheckoutBlock.ShippingQuoteExpired, block);
    }

    [Fact]
    public void A_quote_in_another_currency_is_refused_never_converted()
    {
        var (block, detail) = ShippingCharge.JudgeQuote(Quote(currency: "AUD"), Store, "JPY", "DE", "10115", Cart, Now);
        Assert.Equal(CheckoutBlock.ShippingQuoteCurrencyMismatch, block);
        Assert.Equal("The selected shipping rate is in AUD, but this order is in JPY; choose a rate in JPY.", detail);
    }

    [Fact]
    public void A_negative_quote_is_an_invalid_selection() =>
        Assert.Equal(CheckoutBlock.InvalidShippingSelection, ShippingCharge.JudgeQuote(Quote(amountMinor: -1), Store, "EUR", "DE", "10115", Cart, Now).Block);

    [Fact]
    public void A_quote_for_other_cart_contents_is_refused()
    {
        // One more unit than was quoted: the parcel the quote priced is no longer this cart's (ADR-0080).
        var heavier = ShippingCartSignature.Of([(Product, (Guid?)null, 3)]);
        var (block, detail) = ShippingCharge.JudgeQuote(Quote(), Store, "EUR", "DE", "10115", heavier, Now);
        Assert.Equal(CheckoutBlock.ShippingQuoteCartChanged, block);
        Assert.Equal("Your cart changed since shipping was quoted; get shipping rates again.", detail);
    }

    [Fact]
    public void A_quote_recorded_without_cart_contents_is_refused() =>
        Assert.Equal(CheckoutBlock.ShippingQuoteCartChanged,
            ShippingCharge.JudgeQuote(Quote(cartSignature: null), Store, "EUR", "DE", "10115", Cart, Now).Block);

    [Fact]
    public void The_cart_signature_counts_contents_not_order_or_split_lines()
    {
        var other = Guid.CreateVersion7();
        var variant = Guid.CreateVersion7();
        var a = ShippingCartSignature.Of([(Product, (Guid?)null, 2), (other, variant, 1)]);
        Assert.Equal(a, ShippingCartSignature.Of([(other, variant, 1), (Product, (Guid?)null, 1), (Product, (Guid?)Guid.Empty, 1)]));
        Assert.NotEqual(a, ShippingCartSignature.Of([(Product, (Guid?)null, 2), (other, variant, 2)]));
        Assert.NotEqual(a, ShippingCartSignature.Of([(Product, (Guid?)null, 2), (other, Guid.CreateVersion7(), 1)]));
        Assert.Equal(64, a.Length);
    }
}
