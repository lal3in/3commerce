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

    private static async Task<Results<Created<DevAdminResponse>, BadRequest<string>, Conflict<string>>> Create(
        DevAdminRequest request, ClaimsPrincipal caller, IdentityDbContext db, IPasswordHasher hasher,
        IdentityBootstrapper bootstrapper, TimeProvider time, CancellationToken ct)
    {
        if (!Guid.TryParse(caller.FindFirstValue("tenant"), out var tenantId))
        {
            return TypedResults.BadRequest("The caller carries no tenant.");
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

            userId = await DevAdminSeeder.CreateAdminAsync(db, hasher, bootstrapper, tenantId, email, request.Password, time.GetUtcNow(), ct);
        });

        return userId is { } id
            ? TypedResults.Created($"/admin/users/{id}", new DevAdminResponse(id, email))
            : TypedResults.Conflict("A user with this email already exists.");
    }
}

public sealed record DevAdminRequest(string? Email, string Password);

public sealed record DevAdminResponse(Guid UserId, string Email);
