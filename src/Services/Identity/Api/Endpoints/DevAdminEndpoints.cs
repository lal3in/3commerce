using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Tenancy;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Infrastructure;

namespace ThreeCommerce.Identity.Api.Endpoints;

/// <summary>
/// DEVELOPMENT ONLY (mapped only when the host runs in Development, like Payments' <c>/dev/*</c>): an admin creates a
/// throwaway admin user in their own tenant. The step-up E2E (ADR-0085) needs an admin it can enrol in MFA AFTER that
/// admin signed in — the shared seed admin must stay un-enrolled so every other admin suite signs in with a password.
/// <para>
/// Audit D3 (ADR-0093): <c>platformAdmin: false</c> creates a TENANT admin (not platform staff), and <c>tenantId</c> names
/// an existing tenant to create it in (platform staff only, like any cross-tenant act) — the fixture for checking that a
/// tenant admin's console stays inside its tenant. Both default to the old behaviour (platform admin, caller's tenant).
/// </para>
/// </summary>
public static class DevAdminEndpoints
{
    public static IEndpointRouteBuilder MapDevAdmins(this IEndpointRouteBuilder app)
    {
        app.MapPost("/dev/admins", Create)
            .WithTags("Dev")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy)
            .ExcludeFromDescription();
        return app;
    }

    private static async Task<Results<Created<DevAdminResponse>, BadRequest<string>, Conflict<string>, ProblemHttpResult>> Create(
        DevAdminRequest request, ClaimsPrincipal caller, IdentityDbContext db, IPasswordHasher hasher,
        IdentityBootstrapper bootstrapper, TimeProvider time, CancellationToken ct)
    {
        if (AdminTenant.Resolve(caller, request.TenantId, out var tenantId) is { } forbidden)
        {
            return forbidden;
        }

        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, ct))
        {
            return TypedResults.BadRequest("The tenant does not exist.");
        }

        var email = request.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!email.Contains('@') || string.IsNullOrEmpty(request.Password) || request.Password.Length < 12)
        {
            return TypedResults.BadRequest("A valid email and a password of at least 12 characters are required.");
        }

        Guid? userId = null;
        await db.RunInTenantScopeAsync(TenantContext.ForTenant(tenantId), async () =>
        {
            if (await db.Users.AnyAsync(u => u.Email == email, ct))
            {
                return;
            }

            await bootstrapper.SeedPermissionRegistryAsync(tenantId, ct); // the tenant's built-in roles (idempotent)
            userId = await DevAdminSeeder.CreateAdminAsync(
                db, hasher, bootstrapper, tenantId, email, request.Password, time.GetUtcNow(), ct, request.PlatformAdmin ?? true);
        });

        return userId is { } id
            ? TypedResults.Created($"/admin/users/{id}", new DevAdminResponse(id, email))
            : TypedResults.Conflict("A user with this email already exists.");
    }
}

public sealed record DevAdminRequest(string? Email, string Password, bool? PlatformAdmin = null, Guid? TenantId = null);

public sealed record DevAdminResponse(Guid UserId, string Email);
