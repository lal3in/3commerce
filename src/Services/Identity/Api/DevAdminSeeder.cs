using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Tenancy;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Infrastructure;

namespace ThreeCommerce.Identity.Api;

/// <summary>
/// Development convenience only: seeds one admin user from config so admin
/// endpoints are testable. No-ops outside Development or without config.
/// </summary>
public static class DevAdminSeeder
{
    public static async Task SeedAsync(WebApplication app)
    {
        var email = app.Configuration["Identity:SeedAdmin:Email"];
        var password = app.Configuration["Identity:SeedAdmin:Password"];
        if (!app.Environment.IsDevelopment() || string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
        {
            return;
        }

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
        var bootstrapper = scope.ServiceProvider.GetRequiredService<IdentityBootstrapper>();

        if (!await db.Database.CanConnectAsync())
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var tenant = await bootstrapper.EnsureDefaultTenantAsync(default);

        // Seed under the tenant scope so the Users FORCE-RLS WITH CHECK passes (ADR-0024) when the
        // service runs as the non-superuser identity_svc.
        await db.RunInTenantScopeAsync(TenantContext.ForTenant(tenant.Id), async () =>
        {
            if (await db.Users.AnyAsync(u => u.Role == Roles.Admin))
            {
                return;
            }

            await bootstrapper.SeedPermissionRegistryAsync(tenant.Id, default);
            await CreateAdminAsync(db, hasher, bootstrapper, tenant.Id, email, password, now, default);
            app.Logger.LogWarning("DEV: seeded admin user {Email}", email);
        });
    }

    /// <summary>
    /// Creates one admin user (principal + Staff owner membership + the built-in admin role) in <paramref name="tenantId"/>.
    /// The caller holds the tenant scope. Development-only callers: the seeder above and <c>POST /dev/admins</c>.
    /// <paramref name="platformAdmin"/> makes the principal platform staff (the seed admin is; ADR-0093) — false gives a
    /// tenant admin who may act only for <paramref name="tenantId"/>.
    /// </summary>
    public static async Task<Guid> CreateAdminAsync(
        IdentityDbContext db, IPasswordHasher hasher, IdentityBootstrapper bootstrapper, Guid tenantId,
        string email, string password, DateTimeOffset now, CancellationToken ct, bool platformAdmin = true)
    {
        var principal = new ThreeCommerce.Identity.Domain.Tenancy.Principal
        {
            Id = Guid.CreateVersion7(),
            Type = ThreeCommerce.Identity.Domain.Tenancy.PrincipalType.Human,
            DisplayName = email.ToLowerInvariant(),
            IsPlatformAdmin = platformAdmin,
            CreatedAt = now,
        };
        db.Principals.Add(principal);
        var user = new User
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            PrincipalId = principal.Id,
            Email = email.ToLowerInvariant(),
            PasswordHash = hasher.Hash(password),
            EmailVerified = true,
            Role = Roles.Admin,
            CreatedAt = now,
        };
        db.Users.Add(user);
        var membership = await bootstrapper.EnsureMembershipAsync(
            tenantId,
            principal,
            ThreeCommerce.Identity.Domain.Tenancy.MembershipKind.Staff,
            isTenantOwner: true,
            ct);
        await bootstrapper.AssignRoleAsync(membership, Roles.Admin, ct);
        await db.SaveChangesAsync(ct);
        return user.Id;
    }
}
