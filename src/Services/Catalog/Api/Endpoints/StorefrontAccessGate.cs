using ThreeCommerce.BuildingBlocks.Infrastructure.StorefrontAccess;
using ThreeCommerce.Catalog.Domain;

namespace ThreeCommerce.Catalog.Api.Endpoints;

/// <summary>
/// Catalog's storefront access settings (ADR-0083): the shared token key (<c>StorefrontAccess:SigningKey</c>; null =
/// no token ever verifies or is minted, so non-public stores stay closed) and how long a password / preview token lasts.
/// </summary>
public sealed record StorefrontAccessSettings(string? Key, TimeSpan PasswordTokenLifetime, TimeSpan PreviewTokenLifetime)
{
    public static StorefrontAccessSettings From(IConfiguration configuration, IHostEnvironment environment) => new(
        StorefrontAccessToken.ResolveKey(configuration, environment),
        TimeSpan.FromHours(configuration.GetValue<int?>(StorefrontAccessToken.SectionName + ":PasswordTokenHours") ?? 24),
        TimeSpan.FromHours(configuration.GetValue<int?>(StorefrontAccessToken.SectionName + ":PreviewTokenHours") ?? 24));
}

/// <summary>
/// Applies <see cref="StorefrontAccessPolicy"/> to a request (ADR-0083): turns the request's verified access tokens into
/// the policy's two proofs for one store. Every Catalog surface that shows a store — the public config, a
/// storefront-scoped search or product page — asks here, so they always agree.
/// </summary>
public static class StorefrontAccessGate
{
    public static IReadOnlyList<StorefrontAccessGrant> Grants(HttpRequest request, StorefrontAccessSettings settings, TimeProvider clock) =>
        StorefrontAccessToken.ReadGrants(request, settings.Key, clock.GetUtcNow());

    public static StorefrontAccess Evaluate(Storefront storefront, IReadOnlyList<StorefrontAccessGrant> grants)
    {
        var preview = grants.Any(g => g.StorefrontId == storefront.Id && g.Kind == StorefrontAccessKind.Preview);
        var version = StorefrontAccessToken.PasswordVersion(storefront.AccessPasswordHash);
        var password = version.Length > 0 && grants.Any(g =>
            g.StorefrontId == storefront.Id && g.Kind == StorefrontAccessKind.Password && g.Version == version);
        return StorefrontAccessPolicy.Decide(storefront.State, storefront.Visibility, preview, password);
    }
}
