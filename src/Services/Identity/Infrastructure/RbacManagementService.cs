using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Domain.Authz;
using ThreeCommerce.Identity.Domain.Tenancy;
using ThreeCommerce.Identity.Infrastructure.Sessions;

namespace ThreeCommerce.Identity.Infrastructure;

/// <summary>
/// Mutates dynamic RBAC data and invalidates affected principals' claim versions so gateway
/// session introspection re-evaluates permissions promptly after role/membership changes.
/// </summary>
public sealed class RbacManagementService(IdentityDbContext db, ISessionCache sessionCache)
{
    /// <summary>
    /// Replaces a custom role's permissions. A built-in or system role's permission set is code-defined — the bootstrapper
    /// re-applies its template at every login, so an edit would not stick — and is refused (audit D3): duplicate the role
    /// to customise it.
    /// </summary>
    public async Task<SetRolePermissionsResult> SetRolePermissionsAsync(Guid roleId, IReadOnlyList<string> permissionKeys, CancellationToken cancellationToken,
        Func<Role, IReadOnlyList<string>, CancellationToken, Task>? staged = null)
    {
        var role = await db.Roles.Include(r => r.Permissions)
            .SingleOrDefaultAsync(r => r.Id == roleId, cancellationToken);
        if (role is null)
        {
            return SetRolePermissionsResult.NotFound;
        }

        if (role.IsBuiltIn || role.IsSystem)
        {
            return SetRolePermissionsResult.BuiltIn;
        }

        var before = role.Permissions.Select(p => p.PermissionKey).OrderBy(k => k, StringComparer.Ordinal).ToList();
        RbacRules.SetPermissions(role, permissionKeys);
        await InvalidatePrincipalsForRoleAsync(roleId, cancellationToken);
        if (staged is not null)
        {
            await staged(role, before, cancellationToken); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(cancellationToken);
        return SetRolePermissionsResult.Updated;
    }

    /// <summary>
    /// Assigns a role to a tenant membership. The role must belong to the membership's own tenant (audit D3): a role of
    /// another tenant — or a tenant-less template — would grant that tenant's permission set inside this one.
    /// </summary>
    public async Task<AssignRoleResult> AssignRoleAsync(Guid membershipId, Guid roleId, CancellationToken cancellationToken,
        Func<Guid, CancellationToken, Task>? staged = null)
    {
        var membershipTenant = await db.TenantMemberships.Where(m => m.Id == membershipId)
            .Select(m => (Guid?)m.TenantId).SingleOrDefaultAsync(cancellationToken);
        var roleTenant = await db.Roles.Where(r => r.Id == roleId)
            .Select(r => new { r.TenantId }).SingleOrDefaultAsync(cancellationToken);
        if (membershipTenant is null || roleTenant is null)
        {
            return AssignRoleResult.NotFound;
        }

        if (roleTenant.TenantId != membershipTenant)
        {
            return AssignRoleResult.TenantMismatch;
        }

        var exists = await db.MembershipRoles.AnyAsync(
            mr => mr.TenantMembershipId == membershipId && mr.RoleId == roleId,
            cancellationToken);
        if (exists)
        {
            return AssignRoleResult.Assigned;
        }

        db.MembershipRoles.Add(new MembershipRole { TenantMembershipId = membershipId, RoleId = roleId });
        await InvalidatePrincipalForMembershipAsync(membershipId, cancellationToken);
        if (staged is not null)
        {
            await staged(membershipTenant.Value, cancellationToken); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(cancellationToken);
        return AssignRoleResult.Assigned;
    }

    public async Task RemoveRoleAsync(
        Guid membershipId, Guid roleId, CancellationToken cancellationToken, Func<Guid, CancellationToken, Task>? staged = null)
    {
        var existing = await db.MembershipRoles.SingleOrDefaultAsync(
            mr => mr.TenantMembershipId == membershipId && mr.RoleId == roleId,
            cancellationToken);
        if (existing is null)
        {
            return;
        }

        db.MembershipRoles.Remove(existing);
        await InvalidatePrincipalForMembershipAsync(membershipId, cancellationToken);
        if (staged is not null)
        {
            var tenantId = await db.TenantMemberships.Where(m => m.Id == membershipId)
                .Select(m => m.TenantId).SingleAsync(cancellationToken);
            await staged(tenantId, cancellationToken); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Deletes a custom role. Refuses built-in roles and roles still assigned to members.</summary>
    public async Task<DeleteRoleResult> DeleteRoleAsync(
        Guid roleId, CancellationToken cancellationToken, Func<Role, CancellationToken, Task>? staged = null)
    {
        var role = await db.Roles.Include(r => r.Permissions).SingleOrDefaultAsync(r => r.Id == roleId, cancellationToken);
        if (role is null)
        {
            return DeleteRoleResult.NotFound;
        }

        if (role.IsBuiltIn)
        {
            return DeleteRoleResult.BuiltIn;
        }

        if (await db.MembershipRoles.AnyAsync(mr => mr.RoleId == roleId, cancellationToken))
        {
            return DeleteRoleResult.InUse;
        }

        db.Roles.Remove(role);
        if (staged is not null)
        {
            await staged(role, cancellationToken); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(cancellationToken);
        return DeleteRoleResult.Deleted;
    }

    private async Task InvalidatePrincipalsForRoleAsync(Guid roleId, CancellationToken cancellationToken)
    {
        var principalIds = await db.MembershipRoles
            .Where(mr => mr.RoleId == roleId)
            .Join(db.TenantMemberships, mr => mr.TenantMembershipId, m => m.Id, (_, m) => m.PrincipalId)
            .Distinct()
            .ToListAsync(cancellationToken);

        await InvalidatePrincipalsAsync(principalIds, cancellationToken);
    }

    private async Task InvalidatePrincipalForMembershipAsync(Guid membershipId, CancellationToken cancellationToken)
    {
        var principalId = await db.TenantMemberships
            .Where(m => m.Id == membershipId)
            .Select(m => m.PrincipalId)
            .SingleAsync(cancellationToken);

        await InvalidatePrincipalsAsync([principalId], cancellationToken);
    }

    private async Task InvalidatePrincipalsAsync(IEnumerable<Guid> principalIds, CancellationToken cancellationToken)
    {
        var ids = principalIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        var principals = await db.Principals.Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken);
        foreach (var principal in principals)
        {
            principal.ClaimsVersion++;
        }

        // A ClaimsVersion bump invalidates live sessions in Postgres; drop the affected users' cached
        // introspections too so a stale role/permission set can't be served from cache (ADR-0044).
        // Over-invalidation is safe (a cache miss just re-reads Postgres), so this need not await the commit.
        var userIds = await db.Users
            .Where(u => u.PrincipalId != null && ids.Contains(u.PrincipalId.Value))
            .Select(u => u.Id)
            .ToListAsync(cancellationToken);
        foreach (var userId in userIds)
        {
            await sessionCache.InvalidateUserAsync(userId, cancellationToken);
        }
    }
}

public enum SetRolePermissionsResult
{
    Updated,
    NotFound,
    BuiltIn,
}

public enum AssignRoleResult
{
    Assigned,
    NotFound,
    TenantMismatch,
}

public enum DeleteRoleResult
{
    Deleted,
    NotFound,
    BuiltIn,
    InUse,
}
