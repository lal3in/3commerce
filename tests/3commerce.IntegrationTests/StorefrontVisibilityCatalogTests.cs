using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.StorefrontAccess;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Identity.Domain;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// ADR-0083 (audit B4, security F-M, plan D5) on Catalog's anonymous surfaces: the public storefront config and a
/// storefront-scoped search / product page show a store only to a caller who may see it — Public + Active to anyone, a
/// Password store with its access token (403 + id/name for the password page without), Private / InviteOnly / Preview
/// only with an operator's preview token (404, exactly like an unknown store, without). Plus the password gate itself
/// (Argon2id, a wrong password is 401) and the operator's preview link.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase2Collection.Name)]
public class StorefrontVisibilityCatalogTests(Phase2Fixture fixture) : IAsyncLifetime
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<ThreeCommerce.Catalog.Api.IApiMarker> _catalog = null!;
    private HttpClient _admin = null!;
    private HttpClient _anonymous = null!;

    private sealed record StorefrontDto(Guid Id, string Name, int State, int Visibility, bool HasAccessPassword);
    private sealed record PublicConfigDto(Guid Id, string Name, string Currency, bool Indexable);
    private sealed record AccessDto(Guid StorefrontId, string Token, DateTimeOffset ExpiresAt);
    private sealed record PreviewLinkDto(Guid StorefrontId, string Token, DateTimeOffset ExpiresAt, string Path);

    public Task InitializeAsync()
    {
        _catalog = fixture.CreateCatalogFactory();
        _admin = _catalog.CreateClient();
        _admin.DefaultRequestHeaders.Add(
            InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(Guid.CreateVersion7(), Roles.Admin, tenantId: Tenant.ToString()));
        _anonymous = _catalog.CreateClient();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _admin.Dispose();
        _anonymous.Dispose();
        _catalog.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_public_active_store_is_shown_and_indexable()
    {
        var (store, slug) = await CreateAsync(visibility: 4, state: 3);
        var config = await ConfigAsync(slug);
        Assert.Equal(HttpStatusCode.OK, config.StatusCode);
        var body = (await config.Content.ReadFromJsonAsync<PublicConfigDto>())!;
        Assert.Equal(store, body.Id);
        Assert.True(body.Indexable);
        Assert.Equal(HttpStatusCode.OK, (await SearchAsync(store)).StatusCode);
    }

    [Theory]
    [InlineData(1)] // Private
    [InlineData(3)] // InviteOnly — no invite model, so it behaves as Private
    public async Task A_private_store_is_404_everywhere_until_a_preview_token(int visibility)
    {
        var (store, slug) = await CreateAsync(visibility: 4, state: 3);
        await UpdateAsync(store, slug, visibility, accessPassword: null); // an operator hides a live store

        Assert.Equal(HttpStatusCode.NotFound, (await ConfigAsync(slug)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SearchAsync(store)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anonymous.GetAsync($"/products/no-such-slug?storefrontId={store}")).StatusCode);
        // Its unlock endpoint does not exist for it either (never reveals a hidden store).
        Assert.Equal(HttpStatusCode.NotFound, (await _anonymous.PostAsJsonAsync($"/storefronts/{store}/access", new { password = "anything-at-all" })).StatusCode);

        var preview = await PreviewLinkAsync(store);
        var opened = await ConfigAsync(slug, preview.Token);
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        Assert.False((await opened.Content.ReadFromJsonAsync<PublicConfigDto>())!.Indexable); // reached by token → noindex
        Assert.Equal(HttpStatusCode.OK, (await SearchAsync(store, preview.Token)).StatusCode);
    }

    [Fact]
    public async Task A_password_store_shows_only_its_password_page_until_the_right_password()
    {
        var (store, slug) = await CreateAsync(visibility: 2, state: 3, accessPassword: "members-only-2026");

        var locked = await ConfigAsync(slug);
        Assert.Equal(HttpStatusCode.Forbidden, locked.StatusCode);
        Assert.Equal("application/problem+json", locked.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await locked.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(store, problem.GetProperty("storefrontId").GetGuid());
        Assert.Equal(2, problem.GetProperty("storefrontAccess").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await SearchAsync(store)).StatusCode);
        // The currency fallback never lands on it.
        Assert.NotEqual(HttpStatusCode.OK, (await _anonymous.GetAsync($"/storefronts/public?currency=QPW")).StatusCode);

        var wrong = await _anonymous.PostAsJsonAsync($"/storefronts/{store}/access", new { password = "members-only-2025" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("application/problem+json", wrong.Content.Headers.ContentType?.MediaType);

        var right = await _anonymous.PostAsJsonAsync($"/storefronts/{store}/access", new { password = "members-only-2026" });
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        var access = (await right.Content.ReadFromJsonAsync<AccessDto>())!;
        Assert.Equal(store, access.StorefrontId);
        Assert.True(access.ExpiresAt > DateTimeOffset.UtcNow.AddHours(1));

        var open = await ConfigAsync(slug, access.Token);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        Assert.False((await open.Content.ReadFromJsonAsync<PublicConfigDto>())!.Indexable);
        Assert.Equal(HttpStatusCode.OK, (await SearchAsync(store, access.Token)).StatusCode);

        // Editing other settings keeps the password (and so the token)…
        await UpdateAsync(store, slug, 2, accessPassword: null);
        Assert.Equal(HttpStatusCode.OK, (await ConfigAsync(slug, access.Token)).StatusCode);
        // …a NEW password revokes every token minted for the old one.
        await UpdateAsync(store, slug, 2, accessPassword: "members-only-2027");
        Assert.Equal(HttpStatusCode.Forbidden, (await ConfigAsync(slug, access.Token)).StatusCode);
    }

    [Fact]
    public async Task A_password_store_cannot_be_saved_without_a_password_and_never_returns_the_hash()
    {
        var create = await _admin.PostAsJsonAsync("/admin/storefronts", new
        {
            tenantId = Tenant,
            name = $"Pw-{Guid.NewGuid():N}",
            visibility = 2,
            currency = "EUR",
        });
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Contains("AccessPassword", await create.Content.ReadAsStringAsync());

        var (store, _) = await CreateAsync(visibility: 2, state: 1, accessPassword: "a-good-password");
        var listed = await _admin.GetFromJsonAsync<List<JsonElement>>($"/admin/storefronts?tenantId={Tenant}");
        var row = listed!.Single(s => s.GetProperty("id").GetGuid() == store);
        Assert.True(row.GetProperty("hasAccessPassword").GetBoolean());
        Assert.False(row.TryGetProperty("accessPasswordHash", out _));
    }

    [Fact]
    public async Task A_preview_store_is_hidden_without_its_preview_link_and_a_draft_has_no_link()
    {
        var (store, slug) = await CreateAsync(visibility: 4, state: 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsync($"/admin/storefronts/{store}/preview-link", null)).StatusCode);

        (await _admin.PostAsync($"/admin/storefronts/{store}/preview", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await ConfigAsync(slug)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SearchAsync(store)).StatusCode);

        var link = await PreviewLinkAsync(store);
        Assert.StartsWith("/preview/storefront?token=", link.Path);
        Assert.EndsWith($"&to=%2F{slug}", link.Path);
        Assert.Equal(HttpStatusCode.OK, (await ConfigAsync(slug, link.Token)).StatusCode);
        // A token for one store opens no other store.
        var (other, otherSlug) = await CreateAsync(visibility: 4, state: 2);
        Assert.Equal(HttpStatusCode.NotFound, (await ConfigAsync(otherSlug, link.Token)).StatusCode);
        Assert.NotEqual(store, other);
    }

    // Creates a store of the default tenant with a unique slug, then forces its lifecycle state (1 Draft, 2 Preview,
    // 3 Active) — activation's go-live readiness (ADR-0042) is not what this suite is about.
    private async Task<(Guid Id, string Slug)> CreateAsync(int visibility, int state, string? accessPassword = null)
    {
        var slug = $"vis-{Guid.NewGuid():N}"[..16];
        var create = await _admin.PostAsJsonAsync("/admin/storefronts", new
        {
            tenantId = Tenant,
            name = $"Vis-{Guid.NewGuid():N}",
            visibility,
            accessPassword,
            publicUrl = $"http://localhost:3000/{slug}",
            currency = visibility == 2 ? "QPW" : "EUR",
            taxRegime = 2,
            taxRateBasisPoints = 2000,
        });
        var raw = await create.Content.ReadAsStringAsync();
        Assert.True(create.StatusCode == HttpStatusCode.Created, raw);
        var id = JsonDocument.Parse(raw).RootElement.GetProperty("id").GetGuid();
        if (state != 1)
        {
            using var scope = _catalog.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog."Storefronts" SET "State" = {state} WHERE "Id" = {id}""");
        }

        return (id, slug);
    }

    private async Task UpdateAsync(Guid store, string slug, int visibility, string? accessPassword)
    {
        var current = (await _admin.GetFromJsonAsync<List<JsonElement>>($"/admin/storefronts?tenantId={Tenant}"))!
            .Single(s => s.GetProperty("id").GetGuid() == store);
        var update = await _admin.PutAsJsonAsync($"/admin/storefronts/{store}", new
        {
            name = current.GetProperty("name").GetString(),
            visibility,
            accessPassword,
            publicUrl = $"http://localhost:3000/{slug}",
            currency = current.GetProperty("currency").GetString(),
            taxRegime = 2,
            taxRateBasisPoints = 2000,
        });
        Assert.True(update.IsSuccessStatusCode, await update.Content.ReadAsStringAsync());
    }

    private async Task<PreviewLinkDto> PreviewLinkAsync(Guid store)
    {
        var response = await _admin.PostAsync($"/admin/storefronts/{store}/preview-link", null);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<PreviewLinkDto>())!;
    }

    private Task<HttpResponseMessage> ConfigAsync(string slug, string? token = null) =>
        SendAsync(HttpMethod.Get, $"/storefronts/public?slug={slug}", token);

    private Task<HttpResponseMessage> SearchAsync(Guid store, string? token = null) =>
        SendAsync(HttpMethod.Get, $"/products?storefrontId={store}&pageSize=1", token);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Add(StorefrontAccessToken.Header, token);
        }

        return await _anonymous.SendAsync(request);
    }
}
