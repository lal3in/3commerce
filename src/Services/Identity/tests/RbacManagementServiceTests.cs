using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Identity.Domain.Authz;
using ThreeCommerce.Identity.Domain.Tenancy;
using ThreeCommerce.Identity.Infrastructure;

namespace ThreeCommerce.Identity.Tests;

public class RbacManagementServiceTests
{
    [Fact]
    public async Task Editing_role_permissions_increments_assigned_principals_claim_version()
    {
        await using var db = NewDb();
        var bootstrapper = new IdentityBootstrapper(db, TimeProvider.System);
        var tenant = await bootstrapper.EnsureDefaultTenantAsync(default);
        await bootstrapper.SeedPermissionRegistryAsync(tenant.Id, default);
        var custom = await AddCustomRoleAsync(db, tenant.Id, "ops-custom");
        var principal = await AddPrincipalWithRoleAsync(db, bootstrapper, tenant.Id, custom.Key);
        var before = principal.ClaimsVersion;

        var result = await new RbacManagementService(db, new NoopSessionCache()).SetRolePermissionsAsync(custom.Id, ["order.view"], default);

        Assert.Equal(SetRolePermissionsResult.Updated, result);
        Assert.Equal(before + 1, (await db.Principals.FindAsync(principal.Id))!.ClaimsVersion);
    }

    [Fact]
    public async Task A_built_in_roles_permissions_cannot_be_edited()
    {
        // Audit D3: a built-in role's permission set is code-defined (re-applied at every login) — an edit is refused,
        // and nothing changes.
        await using var db = NewDb();
        var bootstrapper = new IdentityBootstrapper(db, TimeProvider.System);
        var tenant = await bootstrapper.EnsureDefaultTenantAsync(default);
        await bootstrapper.SeedPermissionRegistryAsync(tenant.Id, default);
        var ops = await db.Roles.Include(r => r.Permissions).SingleAsync(r => r.TenantId == tenant.Id && r.Key == "ops");
        var before = ops.Permissions.Select(p => p.PermissionKey).OrderBy(k => k).ToList();

        var result = await new RbacManagementService(db, new NoopSessionCache()).SetRolePermissionsAsync(ops.Id, ["payment.refund"], default);

        Assert.Equal(SetRolePermissionsResult.BuiltIn, result);
        var after = await db.Roles.Where(r => r.Id == ops.Id).SelectMany(r => r.Permissions).Select(p => p.PermissionKey).OrderBy(k => k).ToListAsync();
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Assigning_role_increments_members_principal_claim_version()
    {
        await using var db = NewDb();
        var bootstrapper = new IdentityBootstrapper(db, TimeProvider.System);
        var tenant = await bootstrapper.EnsureDefaultTenantAsync(default);
        await bootstrapper.SeedPermissionRegistryAsync(tenant.Id, default);
        var principal = await AddPrincipalWithRoleAsync(db, bootstrapper, tenant.Id, "support");
        var membershipId = await db.TenantMemberships.Where(m => m.PrincipalId == principal.Id).Select(m => m.Id).SingleAsync();
        var financeRoleId = await db.Roles.Where(r => r.TenantId == tenant.Id && r.Key == "finance").Select(r => r.Id).SingleAsync();

        var result = await new RbacManagementService(db, new NoopSessionCache()).AssignRoleAsync(membershipId, financeRoleId, default);

        Assert.Equal(AssignRoleResult.Assigned, result);
        Assert.Equal(2, (await db.Principals.FindAsync(principal.Id))!.ClaimsVersion);
    }

    [Fact]
    public async Task A_role_of_another_tenant_cannot_be_assigned()
    {
        // Audit D3: a role is assignable only within its own tenant.
        await using var db = NewDb();
        var bootstrapper = new IdentityBootstrapper(db, TimeProvider.System);
        var tenant = await bootstrapper.EnsureDefaultTenantAsync(default);
        await bootstrapper.SeedPermissionRegistryAsync(tenant.Id, default);
        var principal = await AddPrincipalWithRoleAsync(db, bootstrapper, tenant.Id, "support");
        var membershipId = await db.TenantMemberships.Where(m => m.PrincipalId == principal.Id).Select(m => m.Id).SingleAsync();
        var foreign = await AddCustomRoleAsync(db, Guid.CreateVersion7(), "foreign-admin");

        var result = await new RbacManagementService(db, new NoopSessionCache()).AssignRoleAsync(membershipId, foreign.Id, default);

        Assert.Equal(AssignRoleResult.TenantMismatch, result);
        Assert.False(await db.MembershipRoles.AnyAsync(mr => mr.TenantMembershipId == membershipId && mr.RoleId == foreign.Id));
        Assert.Equal(1, (await db.Principals.FindAsync(principal.Id))!.ClaimsVersion);
    }

    private static async Task<Role> AddCustomRoleAsync(IdentityDbContext db, Guid tenantId, string key)
    {
        var role = new Role { Id = Guid.CreateVersion7(), TenantId = tenantId, Key = key, Name = key, CreatedAt = DateTimeOffset.UtcNow };
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        return role;
    }

    private static async Task<Principal> AddPrincipalWithRoleAsync(
        IdentityDbContext db,
        IdentityBootstrapper bootstrapper,
        Guid tenantId,
        string roleKey)
    {
        var principal = new Principal
        {
            Id = Guid.CreateVersion7(),
            Type = PrincipalType.Human,
            DisplayName = $"{roleKey}@example.test",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Principals.Add(principal);
        var membership = await bootstrapper.EnsureMembershipAsync(tenantId, principal, MembershipKind.Staff, isTenantOwner: false, default);
        await bootstrapper.AssignRoleAsync(membership, roleKey, default);
        await db.SaveChangesAsync();
        return principal;
    }

    private static IdentityDbContext NewDb() => new(new DbContextOptionsBuilder<IdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);
}
