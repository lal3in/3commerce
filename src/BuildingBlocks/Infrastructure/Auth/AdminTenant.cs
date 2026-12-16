using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Auth;

/// <summary>
/// The tenant an admin request acts for (audit D1, ADR-0091). It comes from the caller's gateway-minted <c>tenant</c>
/// claim — never from a query or body <c>tenantId</c> on its own. A request MAY name a tenant (the Admin console's tenant
/// field, the CLI's <c>--tenant</c>), but that tenant is honoured only when <see cref="InternalClaimsAuth.CanActForTenant"/>
/// allows it: the caller's own tenant, or any tenant for platform staff (<see cref="InternalClaimsAuth.IsPlatformStaff"/>).
/// <list type="bullet">
/// <item>a named tenant the caller cannot act for → <c>403</c> problem+json, <c>errorCode: tenant_forbidden</c>;</item>
/// <item>no tenant claim at all → the same <c>403</c> (fail closed: nothing is resolved from configuration);</item>
/// <item>a resource loaded by id whose tenant the caller cannot act for → the endpoint answers <c>404</c> (not yours),
/// never <c>403</c>, so ids of another tenant's rows are not confirmed to exist.</item>
/// </list>
/// </summary>
public static class AdminTenant
{
    public const string ForbiddenErrorCode = "tenant_forbidden";

    /// <summary>The caller's own tenant (the gateway-minted <c>tenant</c> claim), or null when it carries none.</summary>
    public static Guid? Of(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("tenant"), out var tenant) && tenant != Guid.Empty ? tenant : null;

    /// <summary>
    /// Resolves the tenant the request acts for into <paramref name="tenantId"/>: <paramref name="requested"/> when the caller
    /// may act for it, else the caller's own tenant. Null on success; otherwise the 403 problem to return.
    /// </summary>
    public static ProblemHttpResult? Resolve(ClaimsPrincipal user, Guid? requested, out Guid tenantId)
    {
        tenantId = Guid.Empty;
        if (requested is { } named && named != Guid.Empty)
        {
            if (!InternalClaimsAuth.CanActForTenant(user, named))
            {
                return Forbidden($"You cannot act for tenant {named}.");
            }

            tenantId = named;
            return null;
        }

        if (Of(user) is not { } own)
        {
            return Forbidden("The request carries no tenant.");
        }

        tenantId = own;
        return null;
    }

    /// <summary>Whether the caller may see or change a row of <paramref name="rowTenantId"/> (else: answer 404).</summary>
    public static bool Owns(ClaimsPrincipal user, Guid rowTenantId) => InternalClaimsAuth.CanActForTenant(user, rowTenantId);

    /// <summary>The <c>403 tenant_forbidden</c> problem.</summary>
    public static ProblemHttpResult Forbidden(string detail) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "Tenant not allowed",
            detail: detail,
            extensions: new Dictionary<string, object?> { ["errorCode"] = ForbiddenErrorCode });
}
