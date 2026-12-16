using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.Identity.Infrastructure;

namespace ThreeCommerce.Identity.Api.Endpoints;

/// <summary>
/// Identity's own Policy Enforcement Point for the RBAC admin surface (audit D3, ADR-0093). The <c>Admin</c> role policy
/// only says "a back-office caller"; this asks the PDP — in process, the same <see cref="PolicyDecisionService"/> the
/// services' <see cref="PermissionGate"/> reaches over HTTP — whether the caller's roles in its own tenant grant the
/// registry permission (<c>rbac.role.view</c> / <c>rbac.role.manage</c>). Platform staff are granted everything, as in the
/// PDP. A denial is the same <c>403 permission_denied</c> problem as <see cref="PermissionGate"/>, audited as Denied.
/// </summary>
internal static class RbacPermission
{
    public const string View = "rbac.role.view";
    public const string Manage = "rbac.role.manage";

    public static async Task<ProblemHttpResult?> DenyUnlessAllowedAsync(
        ClaimsPrincipal user, string permissionKey, string resourceType, string resourceId, string action,
        PolicyDecisionService pdp, IAuditRecorder audit, IdentityDbContext db, CancellationToken ct)
    {
        if (Guid.TryParse(user.FindFirstValue("sub"), out var userId)
            && Guid.TryParse(user.FindFirstValue("tenant"), out var tenantId)
            && await pdp.ResolveUserContextAsync(userId, tenantId, ct) is { } context
            && (context.IsPlatformAdmin || context.Has(permissionKey)))
        {
            return null;
        }

        var ownTenant = Guid.TryParse(user.FindFirstValue("tenant"), out var claimed) ? claimed : Guid.Empty;
        if (ownTenant != Guid.Empty)
        {
            await audit.RecordAsync(user.DeniedAttempt(
                ownTenant, resourceType, resourceId, action, $"missing permission {permissionKey}"), ct);
            await db.SaveChangesAsync(ct); // flush the audit publish through the bus outbox
        }

        return TypedResults.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "Permission required",
            detail: $"This action requires the '{permissionKey}' permission.",
            extensions: new Dictionary<string, object?>
            {
                ["errorCode"] = PermissionGate.DeniedErrorCode,
                ["permission"] = permissionKey,
                ["platformOnly"] = false,
            });
    }
}
