using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Auth;

/// <summary>
/// Service-side half of ADR-0012: validates the short-lived ES256 JWT the gateway
/// forwards in X-Internal-Claims. Services hold ONLY the public key — they can
/// verify claims but never mint them.
/// </summary>
public static class InternalClaimsAuth
{
    public const string HeaderName = "X-Internal-Claims";
    public const string Issuer = "3commerce-gateway";
    public const string Audience = "3commerce-internal";

    public const string CustomerPolicy = "Customer";
    public const string AdminPolicy = "Admin";

    /// <summary>External supplier-portal surface: supplier logins plus operators (admin/master).</summary>
    public const string SupplierPolicy = "Supplier";

    public const string SupplierRole = "supplier";

    /// <summary>Platform-scope operator role: may act across tenants. No user carries it yet by default.</summary>
    public const string MasterRole = "master";

    /// <summary>
    /// The gateway-minted claim (value <c>"true"</c>) that marks platform staff: a session whose principal is explicitly
    /// <c>Principal.IsPlatformAdmin</c> in Identity (audit D3, ADR-0093). The role claim stays <c>admin</c>; this flag is
    /// what lets a platform admin act for another tenant. A tenant admin never carries it.
    /// </summary>
    public const string PlatformAdminClaim = "platform_admin";

    /// <summary>
    /// Platform staff: the <see cref="PlatformAdminClaim"/> flag the gateway mints from <c>Principal.IsPlatformAdmin</c>,
    /// or the <see cref="MasterRole"/> (service tokens and older callers). Only platform staff may act across tenants.
    /// </summary>
    public static bool IsPlatformStaff(ClaimsPrincipal principal) =>
        principal.IsInRole(MasterRole)
        || string.Equals(principal.FindFirstValue(PlatformAdminClaim), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Supplier self-scope guard: an operator (admin/master) may act on any supplier, but a
    /// <see cref="SupplierRole"/> login may only touch the entity in its <c>supplier_entity</c> claim.
    /// </summary>
    public static bool CanActForSupplier(ClaimsPrincipal principal, Guid entityId) =>
        principal.IsInRole("admin") || principal.IsInRole(MasterRole)
        || (Guid.TryParse(principal.FindFirstValue("supplier_entity"), out var own) && own == entityId);

    /// <summary>The supplier entity a supplier login is scoped to, or null (operators carry no binding).</summary>
    public static Guid? SupplierEntityId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue("supplier_entity"), out var id) ? id : null;

    /// <summary>
    /// Cross-tenant guard for admin surfaces that take an explicit tenantId (aui_8 note / rev_9):
    /// a tenant admin may only act on THEIR OWN tenant (the "tenant" claim the gateway minted);
    /// acting on another tenant requires platform staff (<see cref="IsPlatformStaff"/>: the explicit
    /// <see cref="PlatformAdminClaim"/> flag or the <see cref="MasterRole"/>, ADR-0093).
    /// </summary>
    public static bool CanActForTenant(ClaimsPrincipal principal, Guid tenantId) =>
        IsPlatformStaff(principal)
        || (Guid.TryParse(principal.FindFirstValue("tenant"), out var own) && own == tenantId);

    public static IServiceCollection AddInternalClaimsAuth(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment? environment = null)
    {
        var publicKeyPem = configuration["InternalAuth:PublicKey"]
            ?? throw new InvalidOperationException("InternalAuth:PublicKey is not configured.");

        // Launch gate (BL-11): never run the committed dev key outside Development.
        DevSecretGuard.EnsureProductionKey(publicKeyPem, IsDevelopment(environment));

        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(publicKeyPem);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = Issuer,
                    ValidAudience = Audience,
                    IssuerSigningKey = new ECDsaSecurityKey(ecdsa),
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = "sub",
                    RoleClaimType = "role",
                };
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        if (context.Request.Headers.TryGetValue(HeaderName, out var value))
                        {
                            context.Token = value.ToString();
                        }

                        return Task.CompletedTask;
                    },
                };
            });

        services.AddAuthorization(options =>
        {
            options.AddPolicy(CustomerPolicy, policy => policy.RequireRole("customer", "admin", MasterRole));
            options.AddPolicy(AdminPolicy, policy => policy.RequireRole("admin", MasterRole));
            options.AddPolicy(SupplierPolicy, policy => policy.RequireRole(SupplierRole, "admin", MasterRole));
        });

        return services;
    }

    private static bool IsDevelopment(IHostEnvironment? environment) =>
        environment?.IsDevelopment()
        ?? string.Equals(
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                ?? "Production",
            "Development",
            StringComparison.OrdinalIgnoreCase);
}
