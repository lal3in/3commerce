using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Domain.Authz;
using ThreeCommerce.Identity.Infrastructure;
using PermissionRiskLevel = ThreeCommerce.Identity.Domain.Authz.PermissionRiskLevel;

namespace ThreeCommerce.Identity.Api.Endpoints;

public static class AdminRbacEndpoints
{
    public static IEndpointRouteBuilder MapAdminRbac(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/rbac")
            .WithTags("Admin RBAC")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy);

        group.MapGet("/permissions", ListPermissions);
        group.MapGet("/roles", ListRoles);
        // RBAC changes need a fresh MFA step-up (ADR-0085, D7): 403 step_up_required otherwise.
        group.MapPost("/roles", CreateRole).RequireStepUp("identity.rbac.role.create");
        group.MapPut("/roles/{id:guid}/permissions", SetRolePermissions).RequireStepUp("identity.rbac.role.permissions");
        group.MapDelete("/roles/{id:guid}", DeleteRole).RequireStepUp("identity.rbac.role.delete");
        group.MapPost("/memberships/{membershipId:guid}/roles/{roleId:guid}", AssignRole).RequireStepUp("identity.rbac.membership.assign");
        group.MapDelete("/memberships/{membershipId:guid}/roles/{roleId:guid}", RemoveRole).RequireStepUp("identity.rbac.membership.remove");
        group.MapGet("/principals/{principalId:guid}/effective-permissions", EffectivePermissions);

        return app;
    }

    private static async Task<Ok<List<PermissionResponse>>> ListPermissions(
        IdentityDbContext db, CancellationToken cancellationToken)
    {
        var items = await db.Permissions.AsNoTracking()
            .OrderBy(p => p.Key)
            .Select(p => new PermissionResponse(p.Key, p.Description, p.RiskLevel))
            .ToListAsync(cancellationToken);
        // The permissions a role can be given: a platform-only one is never grantable (ADR-0092), so it isn't offered.
        return TypedResults.Ok(items.Where(p => !PermissionRegistry.IsPlatformOnly(p.Key)).ToList());
    }

    // Audit D3 (ADR-0093): every RBAC endpoint acts only inside a tenant the caller may act for (AdminTenant: its own
    // tenant claim, or any tenant for platform staff) — a named other tenant is 403 tenant_forbidden, another tenant's role
    // or membership by id is 404 — and asks the PDP for the registry permission (rbac.role.view / rbac.role.manage).

    private static async Task<Results<Ok<List<RoleResponse>>, ProblemHttpResult>> ListRoles(
        Guid? tenantId, ClaimsPrincipal user, IdentityDbContext db, PolicyDecisionService pdp, IAuditRecorder audit,
        CancellationToken cancellationToken)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        if (await RbacPermission.DenyUnlessAllowedAsync(user, RbacPermission.View, "Role", tenant.ToString(),
                "identity.role.list", pdp, audit, db, cancellationToken) is { } denied)
        {
            return denied;
        }

        var roles = await db.Roles.AsNoTracking()
            .Include(r => r.Permissions)
            .Where(r => r.TenantId == tenant)
            .OrderBy(r => r.Name)
            .Select(r => ToResponse(r))
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(roles);
    }

    private static async Task<Results<Created<RoleResponse>, Conflict<string>, ValidationProblem, ProblemHttpResult>> CreateRole(
        CreateRoleRequest request,
        IdentityDbContext db,
        IAuditRecorder audit,
        PolicyDecisionService pdp,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (AdminTenant.Resolve(user, request.TenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        if (await RbacPermission.DenyUnlessAllowedAsync(user, RbacPermission.Manage, "Role", request.Key,
                "identity.role.create", pdp, audit, db, cancellationToken) is { } denied)
        {
            return denied;
        }

        if (await db.Roles.AnyAsync(r => r.TenantId == tenant && r.Key == request.Key, cancellationToken))
        {
            return TypedResults.Conflict($"Role key '{request.Key}' already exists for this tenant.");
        }

        try
        {
            RbacRules.EnsureKnownPermissions(request.PermissionKeys ?? []);
        }
        catch (DomainRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PermissionKeys)] = [ex.Message] });
        }

        var role = new Role
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Key = request.Key,
            Name = request.Name,
            Description = request.Description,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        RbacRules.SetPermissions(role, request.PermissionKeys ?? []);
        db.Roles.Add(role);
        await audit.RecordAsync(user.Mutation(
            tenant, "Role", role.Id.ToString(), "identity.role.create", role.Key), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Created($"/admin/rbac/roles/{role.Id}", ToResponse(role));
    }

    private static async Task<Results<NoContent, NotFound, Conflict<string>, ProblemHttpResult>> DeleteRole(
        Guid id,
        ClaimsPrincipal user,
        IdentityDbContext db,
        RbacManagementService rbac,
        PolicyDecisionService pdp,
        IAuditRecorder audit,
        CancellationToken cancellationToken)
    {
        if (!await OwnsRoleAsync(user, id, db, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        if (await RbacPermission.DenyUnlessAllowedAsync(user, RbacPermission.Manage, "Role", id.ToString(),
                "identity.role.delete", pdp, audit, db, cancellationToken) is { } denied)
        {
            return denied;
        }

        return await rbac.DeleteRoleAsync(id, cancellationToken, staged: (role, c) => audit.RecordAsync(user.Mutation(
            role.TenantId ?? AdminTenant.Of(user) ?? Guid.Empty, "Role", role.Id.ToString(), "identity.role.delete", role.Key), c)) switch
        {
            DeleteRoleResult.Deleted => TypedResults.NoContent(),
            DeleteRoleResult.BuiltIn => TypedResults.Conflict("Built-in roles cannot be deleted."),
            DeleteRoleResult.InUse => TypedResults.Conflict("Role is assigned to one or more members — remove those assignments first."),
            _ => TypedResults.NotFound(),
        };
    }

    private static async Task<Results<Ok<RoleResponse>, NotFound, ValidationProblem, ProblemHttpResult>> SetRolePermissions(
        Guid id,
        SetRolePermissionsRequest request,
        ClaimsPrincipal user,
        IdentityDbContext db,
        RbacManagementService rbac,
        PolicyDecisionService pdp,
        IAuditRecorder audit,
        CancellationToken cancellationToken)
    {
        if (!await OwnsRoleAsync(user, id, db, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        if (await RbacPermission.DenyUnlessAllowedAsync(user, RbacPermission.Manage, "Role", id.ToString(),
                "identity.role.set_permissions", pdp, audit, db, cancellationToken) is { } denied)
        {
            return denied;
        }

        try
        {
            switch (await rbac.SetRolePermissionsAsync(id, request.PermissionKeys, cancellationToken,
                    staged: (role, before, c) => audit.RecordAsync(user.Mutation(
                        role.TenantId ?? AdminTenant.Of(user) ?? Guid.Empty, "Role", role.Id.ToString(), "identity.role.set_permissions",
                        $"{role.Key}: [{string.Join(", ", before)}] -> [{string.Join(", ", role.Permissions.Select(p => p.PermissionKey).OrderBy(k => k, StringComparer.Ordinal))}]"), c)))
            {
                case SetRolePermissionsResult.NotFound:
                    return TypedResults.NotFound();
                case SetRolePermissionsResult.BuiltIn:
                    return TypedResults.Problem(
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Built-in role",
                        detail: "A built-in role's permissions are defined by the platform. Duplicate the role to customise it.",
                        extensions: new Dictionary<string, object?> { ["errorCode"] = RoleLockedErrorCode });
            }
        }
        catch (DomainRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PermissionKeys)] = [ex.Message] });
        }

        var role = await db.Roles.AsNoTracking().Include(r => r.Permissions).SingleAsync(r => r.Id == id, cancellationToken);
        return TypedResults.Ok(ToResponse(role));
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> AssignRole(
        Guid membershipId, Guid roleId, ClaimsPrincipal user, IdentityDbContext db, RbacManagementService rbac,
        PolicyDecisionService pdp, IAuditRecorder audit, CancellationToken cancellationToken)
    {
        // Both ends must be the caller's: another tenant's membership or role is "not found".
        if (!await OwnsMembershipAsync(user, membershipId, db, cancellationToken)
            || !await OwnsRoleAsync(user, roleId, db, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        if (await RbacPermission.DenyUnlessAllowedAsync(user, RbacPermission.Manage, "TenantMembership", membershipId.ToString(),
                "identity.membership.assign_role", pdp, audit, db, cancellationToken) is { } denied)
        {
            return denied;
        }

        return await rbac.AssignRoleAsync(membershipId, roleId, cancellationToken,
            staged: (tenant, c) => audit.RecordAsync(user.Mutation(
                tenant, "TenantMembership", membershipId.ToString(), "identity.membership.assign_role", $"role {roleId}"), c)) switch
        {
            AssignRoleResult.Assigned => TypedResults.NoContent(),
            // Platform staff may act for both tenants, but a role still only applies inside its own tenant.
            AssignRoleResult.TenantMismatch => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Role belongs to another tenant",
                detail: "A role can only be assigned to a member of the role's own tenant.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = RoleTenantMismatchErrorCode }),
            _ => TypedResults.NotFound(),
        };
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> RemoveRole(
        Guid membershipId, Guid roleId, ClaimsPrincipal user, IdentityDbContext db, RbacManagementService rbac,
        PolicyDecisionService pdp, IAuditRecorder audit, CancellationToken cancellationToken)
    {
        if (!await OwnsMembershipAsync(user, membershipId, db, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        if (await RbacPermission.DenyUnlessAllowedAsync(user, RbacPermission.Manage, "TenantMembership", membershipId.ToString(),
                "identity.membership.remove_role", pdp, audit, db, cancellationToken) is { } denied)
        {
            return denied;
        }

        await rbac.RemoveRoleAsync(membershipId, roleId, cancellationToken,
            staged: (tenant, c) => audit.RecordAsync(user.Mutation(
                tenant, "TenantMembership", membershipId.ToString(), "identity.membership.remove_role", $"role {roleId}"), c));
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<EffectivePermissionsResponse>, NotFound, ProblemHttpResult>> EffectivePermissions(
        Guid principalId, Guid? tenantId, ClaimsPrincipal user, IdentityDbContext db, PolicyDecisionService policy,
        IAuditRecorder audit, CancellationToken cancellationToken)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        if (await RbacPermission.DenyUnlessAllowedAsync(user, RbacPermission.View, "Principal", principalId.ToString(),
                "identity.principal.effective_permissions", policy, audit, db, cancellationToken) is { } denied)
        {
            return denied;
        }

        var context = await policy.ResolveContextAsync(principalId, tenant, cancellationToken);
        return context is null
            ? TypedResults.NotFound()
            : TypedResults.Ok(new EffectivePermissionsResponse(principalId, tenant, context.GrantedPermissions.OrderBy(p => p).ToList()));
    }

    public const string RoleLockedErrorCode = "role_locked";
    public const string RoleTenantMismatchErrorCode = "role_tenant_mismatch";

    // A role by id is the caller's when its tenant is one the caller may act for. A tenant-less template role belongs to
    // no tenant and is managed only by the platform's code, so it is never "owned" here.
    private static async Task<bool> OwnsRoleAsync(ClaimsPrincipal user, Guid roleId, IdentityDbContext db, CancellationToken ct)
    {
        var role = await db.Roles.AsNoTracking().Where(r => r.Id == roleId).Select(r => new { r.TenantId }).SingleOrDefaultAsync(ct);
        return role?.TenantId is { } tenant && AdminTenant.Owns(user, tenant);
    }

    private static async Task<bool> OwnsMembershipAsync(ClaimsPrincipal user, Guid membershipId, IdentityDbContext db, CancellationToken ct)
    {
        var tenant = await db.TenantMemberships.AsNoTracking().Where(m => m.Id == membershipId)
            .Select(m => (Guid?)m.TenantId).SingleOrDefaultAsync(ct);
        return tenant is { } own && AdminTenant.Owns(user, own);
    }

    private static RoleResponse ToResponse(Role role) => new(
        role.Id,
        role.TenantId,
        role.Key,
        role.Name,
        role.Description,
        role.IsBuiltIn,
        role.IsSystem,
        role.Permissions.Select(p => p.PermissionKey).OrderBy(p => p).ToList());
}

public sealed record PermissionResponse(string Key, string Description, PermissionRiskLevel RiskLevel);

public sealed record RoleResponse(
    Guid Id,
    Guid? TenantId,
    string Key,
    string Name,
    string? Description,
    bool IsBuiltIn,
    bool IsSystem,
    IReadOnlyList<string> PermissionKeys);

/// <summary><paramref name="TenantId"/>: optional — the caller's own tenant when omitted; another tenant only for platform staff.</summary>
public sealed record CreateRoleRequest(
    Guid? TenantId,
    [property: Required, RegularExpression("^[a-z0-9-]+$")] string Key,
    [property: Required] string Name,
    string? Description,
    IReadOnlyList<string>? PermissionKeys);

public sealed record SetRolePermissionsRequest([property: Required] IReadOnlyList<string> PermissionKeys);

public sealed record EffectivePermissionsResponse(Guid PrincipalId, Guid TenantId, IReadOnlyList<string> PermissionKeys);
