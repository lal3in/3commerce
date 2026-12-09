using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.StorefrontAccess;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.Ordering.Api.Endpoints;

/// <summary>
/// The storefront a checkout — or its cart preview — is for, admitted once by ONE rule (ADR-0072). Both
/// <c>POST /checkout</c> and <c>GET /cart/summary</c> call <see cref="ResolveAsync"/>, so what the preview prices
/// is exactly what checkout would charge, and a store checkout refuses is never priced.
/// <para>
/// Storefront VISIBILITY (Private / Password / InviteOnly, Preview by token — ADR-0083) is part of
/// <see cref="CheckoutGate.StorefrontRefusal"/>, which this calls with the request's verified access tokens
/// (<see cref="StorefrontAccessToken.Header"/>, forwarded by the storefront app); nothing else decides admission.
/// </para>
/// </summary>
public static class StorefrontContext
{
    public const string TenantHeader = "X-3C-Tenant-Id";
    public const string StorefrontHeader = "X-3C-Storefront-Id";

    /// <summary>The tenant a request with no gateway tenant header is attributed to (the platform default tenant).</summary>
    public static readonly Guid DefaultTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    /// <summary>
    /// The outcome: the admitted storefront's projected config, or the refusal (<see cref="CheckoutBlock"/> +
    /// shopper-facing sentence). Exactly one of <see cref="Storefront"/> / <see cref="Refusal"/> is meaningful.
    /// </summary>
    public sealed record Resolution(Guid TenantId, StorefrontTaxCopy? Storefront, CheckoutBlock Refusal, string? Message)
    {
        public bool Admitted => Refusal == CheckoutBlock.None && Storefront is not null;
    }

    /// <summary>The gateway's synthetic default store id (stamped for a host with no mapped store) — not a real store.</summary>
    public static Guid SyntheticDefaultStorefrontId(IConfiguration config) =>
        Guid.TryParse(config["Tenancy:DefaultStorefrontId"], out var id) ? id : Guid.Parse("00000000-0000-0000-0000-000000000101");

    /// <summary>
    /// Resolves and admits the storefront: the gateway's real <c>X-3C-Storefront-Id</c> wins, else the client's
    /// <paramref name="clientStorefrontId"/> hint (body or query) — and either way the store must be a projected copy
    /// of THIS tenant (the gateway's <c>X-3C-Tenant-Id</c>), with a currency, and live (<see cref="CheckoutGate"/>).
    /// The copy is fetched as an entity (not a projection) so EF applies the ShipToCountries value converter.
    /// </summary>
    public static async Task<Resolution> ResolveAsync(
        HttpContext http, Guid? clientStorefrontId, OrderingDbContext db, IConfiguration config, CancellationToken ct)
    {
        var tenantId = HeaderGuid(http, TenantHeader) ?? DefaultTenantId;
        var storefrontId = CheckoutGate.ChooseStorefrontId(
            HeaderGuid(http, StorefrontHeader), clientStorefrontId, SyntheticDefaultStorefrontId(config));
        if (storefrontId is not { } id)
        {
            return new Resolution(tenantId, null, CheckoutBlock.StorefrontRequired,
                CheckoutGate.StorefrontRefusalMessage(CheckoutBlock.StorefrontRequired));
        }

        var copy = await db.StorefrontTaxCopies.AsNoTracking().FirstOrDefaultAsync(t => t.StorefrontId == id, ct);
        var (preview, password) = copy is null ? (false, false) : Proofs(http, copy);
        var refusal = CheckoutGate.StorefrontRefusal(copy, tenantId, preview, password);
        return refusal == CheckoutBlock.None
            ? new Resolution(tenantId, copy, CheckoutBlock.None, null)
            : new Resolution(tenantId, null, refusal, CheckoutGate.StorefrontRefusalMessage(refusal));
    }

    /// <summary>
    /// The storefront a request names, by the same precedence as <see cref="ResolveAsync"/> (gateway header first, the
    /// client's hint only when the gateway resolved none) but WITHOUT admitting it — null when there is no store context.
    /// Add-to-cart uses it to refuse a product not published on that store (ADR-0079); checkout re-checks the admitted store.
    /// </summary>
    public static Guid? ChosenStorefrontId(HttpContext http, Guid? clientStorefrontId, IConfiguration config) =>
        CheckoutGate.ChooseStorefrontId(HeaderGuid(http, StorefrontHeader), clientStorefrontId, SyntheticDefaultStorefrontId(config));

    /// <summary>
    /// Whether the request may shop on <paramref name="storefrontId"/> by visibility alone (ADR-0083) — add-to-cart's
    /// check. A store with no copy of this tenant is left to the later gates (publication, checkout's admission).
    /// </summary>
    public static async Task<bool> IsHiddenAsync(HttpContext http, Guid storefrontId, Guid tenantId, OrderingDbContext db, CancellationToken ct)
    {
        var copy = await db.StorefrontTaxCopies.AsNoTracking().FirstOrDefaultAsync(t => t.StorefrontId == storefrontId, ct);
        if (copy is null || copy.TenantId != tenantId)
        {
            return false;
        }

        var (preview, password) = Proofs(http, copy);
        return CheckoutGate.AccessRefusal(copy, preview, password) != CheckoutBlock.None;
    }

    /// <summary>The gateway tenant of the request (the platform default tenant when none was stamped).</summary>
    public static Guid TenantOf(HttpContext http) => HeaderGuid(http, TenantHeader) ?? DefaultTenantId;

    // The request's verified access tokens for this store: an operator's preview token, and a shopper's password token
    // for the store's CURRENT password (a changed password revokes the old tokens).
    private static (bool Preview, bool Password) Proofs(HttpContext http, StorefrontTaxCopy copy)
    {
        var settings = http.RequestServices.GetRequiredService<StorefrontAccessKey>();
        var clock = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var grants = StorefrontAccessToken.ReadGrants(http.Request, settings.Key, clock.GetUtcNow());
        var preview = grants.Any(g => g.StorefrontId == copy.StorefrontId && g.Kind == StorefrontAccessKind.Preview);
        var password = copy.AccessVersion.Length > 0 && grants.Any(g =>
            g.StorefrontId == copy.StorefrontId && g.Kind == StorefrontAccessKind.Password && g.Version == copy.AccessVersion);
        return (preview, password);
    }

    private static Guid? HeaderGuid(HttpContext http, string name) =>
        Guid.TryParse(http.Request.Headers[name].FirstOrDefault(), out var id) ? id : null;
}

/// <summary>
/// Ordering's storefront access-token key (ADR-0083): <c>StorefrontAccess:SigningKey</c>, shared with Catalog (which mints
/// the tokens). Null = no token verifies, so password-protected and preview-only stores take no orders.
/// </summary>
public sealed record StorefrontAccessKey(string? Key);
