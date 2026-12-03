using System.Net;
using System.Net.Http.Json;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Checkout and the cart preview sell only for a REAL storefront of the request's tenant (ADR-0072; audit A2 — money
/// F17, security F-N). The gateway's store header wins; the client's <c>storefrontId</c> (checkout body, summary query)
/// is a hint used only when the gateway resolved no store (its synthetic default), and must then pass the same checks.
/// An unknown, foreign or closed store is a 400 problem — it used to skip the currency, ship-to and live gates and
/// charge 0 % tax, and a known private store's id bought at its offer prices and discount.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class StorefrontTrustTests(Phase3Fixture fixture)
{
    private const string SyntheticDefaultStorefrontId = "00000000-0000-0000-0000-000000000101";
    private static readonly Guid OtherTenantId = new("00000000-0000-0000-0000-0000000000f2");

    private sealed record CheckoutResponseDto(
        Guid OrderId, string ClientSecret, long NetMinor, long DiscountMinor, long ShippingMinor, long TaxMinor,
        long GrossMinor, string Currency, string? Message);

    private sealed record SummaryDto(long SubtotalMinor, long StorefrontDiscountMinor, long PromotionDiscountMinor, long ItemsTotalMinor, string Currency);

    [Fact]
    public async Task An_unknown_storefront_is_refused_never_sold_untaxed()
    {
        using var shopper = await ShopperWithCartAsync(header: Guid.CreateVersion7().ToString(), currency: "QUA");

        await ProblemAssert.CheckoutRefusedAsync(
            await shopper.PostAsJsonAsync("/checkout", CheckoutBody()), HttpStatusCode.BadRequest, 21,
            "This storefront is not available for checkout."); // UnknownStorefront
        await ProblemAssert.CheckoutRefusedAsync(await shopper.GetAsync("/cart/summary"), HttpStatusCode.BadRequest, 21);
    }

    [Fact]
    public async Task Another_tenants_storefront_is_refused_like_an_unknown_one()
    {
        // A live, taxed store of ANOTHER business: the copy lookup is by id, so it is found — and must be refused.
        var foreign = await fixture.SeedStorefrontAsync("QUB", taxRateBasisPoints: 1_000, tenantId: OtherTenantId);
        using var shopper = await ShopperWithCartAsync(header: foreign.ToString(), currency: "QUB");

        await ProblemAssert.CheckoutRefusedAsync(
            await shopper.PostAsJsonAsync("/checkout", CheckoutBody()), HttpStatusCode.BadRequest, 21);
        await ProblemAssert.CheckoutRefusedAsync(await shopper.GetAsync("/cart/summary"), HttpStatusCode.BadRequest, 21);
    }

    [Fact]
    public async Task A_storefront_that_is_not_live_is_refused_by_checkout_and_the_preview()
    {
        var closed = await fixture.SeedStorefrontAsync("QUC", isLive: false);
        using var shopper = await ShopperWithCartAsync(header: closed.ToString(), currency: "QUC");

        await ProblemAssert.CheckoutRefusedAsync(
            await shopper.PostAsJsonAsync("/checkout", CheckoutBody()), HttpStatusCode.BadRequest, 11,
            "This storefront is not currently open for orders."); // StorefrontNotOpen
        await ProblemAssert.CheckoutRefusedAsync(await shopper.GetAsync("/cart/summary"), HttpStatusCode.BadRequest, 11);
    }

    [Fact]
    public async Task A_body_storefront_that_disagrees_with_the_gateway_header_never_wins()
    {
        // The shopper is on a public store (H, 10 % exclusive) and names a private one (P: a store-scoped offer at
        // 6000 and a 50 % storefront-wide discount, no tax). The gateway's header decides: H's catalogue price and
        // H's tax — never P's prices, discount or regime.
        const string currency = "QUD";
        var publicStore = await fixture.SeedStorefrontAsync(currency, taxRateBasisPoints: 1_000);
        var privateStore = await fixture.SeedStorefrontAsync(currency, discountBasisPoints: 5_000);
        var productId = await fixture.SeedProductAsync(10_000, currency);
        var supplierId = Guid.CreateVersion7();
        await fixture.ApproveSupplierAsync(supplierId);
        await fixture.PublishOfferAsync(productId, supplierId, currency, supplierCostMinor: 0, priority: 0,
            storefrontId: privateStore, priceMinor: 6_000);

        using var shopper = fixture.Ordering.CreateClient();
        shopper.DefaultRequestHeaders.Add("X-3C-Storefront-Id", publicStore.ToString());
        (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();

        var summary = (await (await shopper.GetAsync($"/cart/summary?storefrontId={privateStore}")).Content.ReadFromJsonAsync<SummaryDto>())!;
        Assert.Equal(10_000, summary.SubtotalMinor);
        Assert.Equal(0, summary.StorefrontDiscountMinor);

        var order = await CheckoutAsync(shopper, privateStore);
        Assert.Equal(10_000, order.NetMinor);
        Assert.Equal(0, order.DiscountMinor);
        Assert.Equal(1_050, order.TaxMinor); // H's 10 % on (10000 + 499) = 1049.9 → 1050
        Assert.Equal(11_549, order.GrossMinor);
    }

    [Fact]
    public async Task A_body_storefront_is_used_only_when_the_gateway_resolved_none_and_must_still_be_real()
    {
        // The path-based demo store case: the gateway stamps its synthetic default, the storefront app names the store.
        const string currency = "QUE";
        var store = await fixture.SeedStorefrontAsync(currency, taxRateBasisPoints: 1_000);
        var foreign = await fixture.SeedStorefrontAsync(currency, tenantId: OtherTenantId);
        var closed = await fixture.SeedStorefrontAsync(currency, isLive: false);
        using var shopper = await ShopperWithCartAsync(header: SyntheticDefaultStorefrontId, currency: currency);

        // No hint at all: no store context.
        await ProblemAssert.CheckoutRefusedAsync(
            await shopper.PostAsJsonAsync("/checkout", CheckoutBody()), HttpStatusCode.BadRequest, 4); // StorefrontRequired
        await ProblemAssert.CheckoutRefusedAsync(await shopper.GetAsync("/cart/summary"), HttpStatusCode.BadRequest, 4);

        // A hint that is not a live storefront of this tenant is refused exactly like a header would be.
        await ProblemAssert.CheckoutRefusedAsync(
            await shopper.PostAsJsonAsync("/checkout", CheckoutBody(Guid.CreateVersion7())), HttpStatusCode.BadRequest, 21);
        await ProblemAssert.CheckoutRefusedAsync(
            await shopper.PostAsJsonAsync("/checkout", CheckoutBody(foreign)), HttpStatusCode.BadRequest, 21);
        await ProblemAssert.CheckoutRefusedAsync(
            await shopper.PostAsJsonAsync("/checkout", CheckoutBody(closed)), HttpStatusCode.BadRequest, 11);
        await ProblemAssert.CheckoutRefusedAsync(
            await shopper.GetAsync($"/cart/summary?storefrontId={foreign}"), HttpStatusCode.BadRequest, 21);

        // A real one is honoured, at its own rate.
        var summary = (await (await shopper.GetAsync($"/cart/summary?storefrontId={store}")).Content.ReadFromJsonAsync<SummaryDto>())!;
        Assert.Equal(10_000, summary.ItemsTotalMinor);
        var order = await CheckoutAsync(shopper, store);
        Assert.Equal(1_050, order.TaxMinor);
        Assert.Equal(11_549, order.GrossMinor);
    }

    [Theory]
    // Inclusive (EU VAT shape, 20 %): the shopper pays the listed 10499; the contained tax is 10499 × 2000 / 12000
    // = 1749.83 → 1750.
    [InlineData("QUF", 2_000, true, 1_750, 10_499)]
    // Exclusive (US sales tax shape, 8.25 %): added on goods + shipping, 10499 × 0.0825 = 866.17 → 866.
    [InlineData("QUG", 825, false, 866, 11_365)]
    public async Task A_valid_storefront_keeps_its_totals_and_tax(string currency, int bps, bool inclusive, long taxMinor, long grossMinor)
    {
        var store = await fixture.SeedStorefrontAsync(currency, taxRateBasisPoints: bps, taxInclusive: inclusive);
        using var shopper = await ShopperWithCartAsync(header: store.ToString(), currency: currency);

        var summary = (await (await shopper.GetAsync("/cart/summary")).Content.ReadFromJsonAsync<SummaryDto>())!;
        Assert.Equal(10_000, summary.ItemsTotalMinor);

        var order = await CheckoutAsync(shopper);
        Assert.Equal(10_000, order.NetMinor);
        Assert.Equal(499, order.ShippingMinor);
        Assert.Equal(taxMinor, order.TaxMinor);
        Assert.Equal(grossMinor, order.GrossMinor);
    }

    private async Task<HttpClient> ShopperWithCartAsync(string header, string currency)
    {
        var productId = await fixture.SeedProductAsync(10_000, currency);
        var shopper = fixture.Ordering.CreateClient();
        shopper.DefaultRequestHeaders.Add("X-3C-Storefront-Id", header);
        (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        return shopper;
    }

    private static object CheckoutBody(Guid? storefrontId = null) => new
    {
        email = "buyer@example.com",
        storefrontId,
        shippingAddress = new { name = "B", line1 = "1 St", city = "Berlin", postcode = "10115", country = "DE" },
    };

    private static async Task<CheckoutResponseDto> CheckoutAsync(HttpClient shopper, Guid? storefrontId = null)
    {
        var response = await shopper.PostAsJsonAsync("/checkout", CheckoutBody(storefrontId));
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"checkout failed {(int)response.StatusCode}: {raw}");
        return (await response.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;
    }
}
