using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.StorefrontAccess;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// ADR-0083 (audit B4, security F-M, plan D5): checkout, the cart preview and add-to-cart sell on a non-public storefront
/// only to a request carrying that store's access token (<see cref="StorefrontAccessToken.Header"/>, which the storefront
/// app forwards from its HttpOnly per-store cookie). A Private / InviteOnly / Preview store without one answers exactly
/// like an unknown store (400, checkoutBlock 21); a Password store without one is 403 (checkoutBlock 31).
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class StorefrontVisibilityCheckoutTests(Phase3Fixture fixture)
{
    private const string Key = StorefrontAccessToken.DevSigningKey; // the in-process hosts run as Development

    private sealed record CheckoutResponseDto(Guid OrderId, long GrossMinor, string Currency);

    [Theory]
    [InlineData(StorefrontVisibility.Private, "QVA")]
    [InlineData(StorefrontVisibility.InviteOnly, "QVB")]
    public async Task A_private_store_answers_like_an_unknown_one_until_an_operator_preview_token(StorefrontVisibility visibility, string currency)
    {
        var store = await fixture.SeedStorefrontAsync(currency, visibility: visibility);
        using var shopper = await ShopperWithCartAsync(currency);

        await ProblemAssert.CheckoutRefusedAsync(await CheckoutAsync(shopper, store), HttpStatusCode.BadRequest, 21,
            "This storefront is not available for checkout.");
        await ProblemAssert.CheckoutRefusedAsync(await SummaryAsync(shopper, store), HttpStatusCode.BadRequest, 21);
        // A password token is no key to a private store.
        await ProblemAssert.CheckoutRefusedAsync(
            await CheckoutAsync(shopper, store, Token(store, StorefrontAccessKind.Password, "whatever")), HttpStatusCode.BadRequest, 21);

        var placed = await CheckoutAsync(shopper, store, Token(store, StorefrontAccessKind.Preview));
        Assert.True(placed.IsSuccessStatusCode, await placed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_password_store_needs_a_token_for_its_current_password()
    {
        const string currency = "QVC";
        var store = await fixture.SeedStorefrontAsync(currency, visibility: StorefrontVisibility.Password, accessVersion: "current0000000aa");
        using var shopper = await ShopperWithCartAsync(currency);

        await ProblemAssert.CheckoutRefusedAsync(await CheckoutAsync(shopper, store), HttpStatusCode.Forbidden, 31,
            "This storefront is password-protected — enter its password to shop here.");
        await ProblemAssert.CheckoutRefusedAsync(await SummaryAsync(shopper, store), HttpStatusCode.Forbidden, 31);
        // A token for the PREVIOUS password, another store's token, or a forged one opens nothing.
        await ProblemAssert.CheckoutRefusedAsync(
            await CheckoutAsync(shopper, store, Token(store, StorefrontAccessKind.Password, "previous000000bb")), HttpStatusCode.Forbidden, 31);
        await ProblemAssert.CheckoutRefusedAsync(
            await CheckoutAsync(shopper, store, Token(Guid.CreateVersion7(), StorefrontAccessKind.Password, "current0000000aa")), HttpStatusCode.Forbidden, 31);
        var forged = StorefrontAccessToken.Mint("not-the-key-not-the-key-not-the-key-0000", store, StorefrontAccessKind.Password,
            DateTimeOffset.UtcNow.AddHours(1), "current0000000aa");
        await ProblemAssert.CheckoutRefusedAsync(await CheckoutAsync(shopper, store, forged), HttpStatusCode.Forbidden, 31);

        var token = Token(store, StorefrontAccessKind.Password, "current0000000aa");
        var summary = await SummaryAsync(shopper, store, token);
        Assert.True(summary.IsSuccessStatusCode, await summary.Content.ReadAsStringAsync());
        var placed = await CheckoutAsync(shopper, store, token);
        Assert.True(placed.IsSuccessStatusCode, await placed.Content.ReadAsStringAsync());
        Assert.Equal(currency, (await placed.Content.ReadFromJsonAsync<CheckoutResponseDto>())!.Currency);
    }

    [Fact]
    public async Task A_preview_store_sells_only_to_a_preview_token()
    {
        const string currency = "QVD";
        var store = await fixture.SeedStorefrontAsync(currency, isPreview: true);
        using var shopper = await ShopperWithCartAsync(currency);

        await ProblemAssert.CheckoutRefusedAsync(await CheckoutAsync(shopper, store), HttpStatusCode.BadRequest, 21);
        var placed = await CheckoutAsync(shopper, store, Token(store, StorefrontAccessKind.Preview));
        Assert.True(placed.IsSuccessStatusCode, await placed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Add_to_cart_on_a_hidden_store_is_refused_like_an_unknown_store()
    {
        const string currency = "QVE";
        var store = await fixture.SeedStorefrontAsync(currency, visibility: StorefrontVisibility.Private);
        var productId = await fixture.SeedProductAsync(10_000, currency);
        using var shopper = fixture.Ordering.CreateClient();

        using var add = new HttpRequestMessage(HttpMethod.Post, "/cart/items") { Content = JsonContent.Create(new { productId, quantity = 1 }) };
        add.Headers.Add("X-3C-Storefront-Id", store.ToString());
        await ProblemAssert.CartRefusedAsync(await shopper.SendAsync(add), HttpStatusCode.NotFound, 9);

        using var withToken = new HttpRequestMessage(HttpMethod.Post, "/cart/items") { Content = JsonContent.Create(new { productId, quantity = 1 }) };
        withToken.Headers.Add("X-3C-Storefront-Id", store.ToString());
        withToken.Headers.Add(StorefrontAccessToken.Header, Token(store, StorefrontAccessKind.Preview));
        var added = await shopper.SendAsync(withToken);
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Catalog_projects_visibility_and_republish_facts_repairs_a_copy_from_before_it()
    {
        using var admin = fixture.Catalog.CreateClient();
        admin.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(Guid.CreateVersion7(), Roles.Admin));
        var created = await admin.PostAsJsonAsync("/admin/storefronts", new
        {
            tenantId = Phase3Fixture.DefaultTenantId,
            name = $"Vis-{Guid.NewGuid():N}"[..20],
            visibility = 2,
            accessPassword = "a-long-enough-password",
            currency = "QVF",
        });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var store = (await created.Content.ReadFromJsonAsync<IdDto>())!.Id;

        // Catalog's StorefrontConfigChanged carries the visibility, the password's version and its AsOf.
        var copy = await CopyAsync(store, c => c.Visibility == StorefrontVisibility.Password);
        Assert.Equal(16, copy.AccessVersion.Length);
        Assert.NotNull(copy.ConfigAsOf);

        // A copy from before ADR-0083 (the migration made it Private, nothing dated it) …
        using (var scope = fixture.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            await db.StorefrontTaxCopies.Where(c => c.StorefrontId == store).ExecuteUpdateAsync(u => u
                .SetProperty(c => c.Visibility, StorefrontVisibility.Private)
                .SetProperty(c => c.AccessVersion, string.Empty)
                .SetProperty(c => c.ConfigAsOf, (DateTimeOffset?)null));
        }

        // … is repaired by the backfill that dev-up --seed already runs.
        (await admin.PostAsync($"/admin/products/republish-facts?tenantId={Phase3Fixture.DefaultTenantId}", null)).EnsureSuccessStatusCode();
        await CopyAsync(store, c => c.Visibility == StorefrontVisibility.Password && c.AccessVersion.Length == 16);
    }

    private sealed record IdDto(Guid Id);

    private async Task<StorefrontTaxCopy> CopyAsync(Guid store, Func<StorefrontTaxCopy, bool> predicate)
    {
        StorefrontTaxCopy? found = null;
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = fixture.Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                found = await db.StorefrontTaxCopies.AsNoTracking().SingleOrDefaultAsync(c => c.StorefrontId == store);
                return found is not null && predicate(found);
            },
            () => new Xunit.Sdk.XunitException($"Ordering's copy of storefront {store} never reached the expected visibility."),
            TimeSpan.FromSeconds(30));
        return found!;
    }

    // A cart filled on the fixture's public default store (the gateway stand-in), in the store's currency.
    private async Task<HttpClient> ShopperWithCartAsync(string currency)
    {
        var productId = await fixture.SeedProductAsync(10_000, currency);
        var shopper = fixture.Ordering.CreateClient();
        (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        return shopper;
    }

    private static string Token(Guid store, StorefrontAccessKind kind, string? version = null) =>
        StorefrontAccessToken.Mint(Key, store, kind, DateTimeOffset.UtcNow.AddHours(1), version);

    private static async Task<HttpResponseMessage> CheckoutAsync(HttpClient shopper, Guid store, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/checkout")
        {
            Content = JsonContent.Create(new
            {
                email = "visibility@example.com",
                shippingAddress = new { name = "V", line1 = "1 St", city = "Berlin", postcode = "10115", country = "DE" },
            }),
        };
        request.Headers.Add("X-3C-Storefront-Id", store.ToString());
        if (token is not null)
        {
            request.Headers.Add(StorefrontAccessToken.Header, token);
        }

        return await shopper.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SummaryAsync(HttpClient shopper, Guid store, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/cart/summary");
        request.Headers.Add("X-3C-Storefront-Id", store.ToString());
        if (token is not null)
        {
            request.Headers.Add(StorefrontAccessToken.Header, token);
        }

        return await shopper.SendAsync(request);
    }
}
