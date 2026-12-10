using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.BuildingBlocks.Infrastructure.Configuration;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Redis;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.BuildingBlocks.Observability.WebSecurity;
using ThreeCommerce.Identity.Api;
using ThreeCommerce.Identity.Api.Endpoints;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Infrastructure;
using ThreeCommerce.Identity.Infrastructure.Security;
using ThreeCommerce.Identity.Infrastructure.Sessions;

var builder = WebApplication.CreateBuilder(args);
builder.AddContainerConfig();

builder.AddServiceTelemetry("identity");
// Session introspection cache (ADR-0044), OFF by default. When enabled (Sessions:Cache:Enabled) it caches
// the gateway's per-request introspection in Redis; it is invalidated on logout, credential reset, and
// ClaimsVersion bumps, and no-ops when ConnectionStrings:Redis is unset. Postgres stays authoritative.
builder.AddRedis();
builder.Services.Configure<SessionCacheOptions>(builder.Configuration.GetSection("Sessions:Cache"));
builder.Services.AddSingleton<ISessionCache, RedisSessionCache>();
builder.Services.AddApiProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddValidation();
builder.Services.AddDbContext<IdentityDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Database"), o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
builder.Services.AddServiceBus<IdentityDbContext>(builder.Configuration);
builder.Services.AddServiceHealth<IdentityDbContext>();
builder.Services.AddInternalClaimsAuth(builder.Configuration, builder.Environment);
builder.Services.AddAuditRecorder("identity");

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IPasswordHasher, Argon2idPasswordHasher>();
// Platform MFA floor (mt6_10): numeric MfaRequirement, default Disabled; tenants can only strengthen it.
builder.Services.AddSingleton(new MfaPlatformPolicy((MfaRequirement)builder.Configuration.GetValue("Mfa:PlatformMinimum", 0)));
// TOTP secrets are encrypted at rest (ADR-0085): Mfa:SecretKey (+ Mfa:PreviousSecretKeys after a rotation). Development
// falls back to a committed dev key; anywhere else a missing key stops the start.
builder.Services.AddSingleton(TotpSecretProtector.FromConfiguration(
    builder.Configuration["Mfa:SecretKey"], builder.Configuration["Mfa:PreviousSecretKeys"], builder.Environment.IsDevelopment()));
// Step-up MFA before sensitive admin actions (ADR-0085): RBAC changes and operator password resets here.
builder.Services.AddStepUpGate();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<AdminUserService>();
builder.Services.AddScoped<IdentityBootstrapper>();
builder.Services.AddScoped<PolicyDecisionService>();
builder.Services.AddScoped<RbacManagementService>();

// The cookie this service sets reaches the browser through the gateway: Secure outside Development (ADR-0082).
builder.Services.AddCookieSecurity(builder.Configuration, builder.Environment);

var app = builder.Build();

app.UseApiProblemDetails();
app.UseCookieSecurity();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
app.UseAuthentication();
app.UseAuthorization();
app.MapServiceHealth();
app.MapAuth();
app.MapMfa();
app.MapProfile();
app.MapIntrospection();
app.MapAuthz();
app.MapAdminRbac();
app.MapAdminUsers();
if (app.Environment.IsDevelopment())
{
    app.MapDevAdmins(); // E2E: throwaway admins for the step-up flow (ADR-0085) — never mapped outside Development
}

await DevAdminSeeder.SeedAsync(app);
await SealMfaSecretsAsync(app);

app.Run();

// Encrypts TOTP secrets still stored in plaintext (or under a rotated key) — the data half of the ADR-0085 migration.
// Best effort: a database that isn't migrated yet is retried at the next start, and verification re-seals on use.
static async Task SealMfaSecretsAsync(WebApplication app)
{
    try
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        if (!await db.Database.CanConnectAsync())
        {
            return;
        }

        await MfaSecretSealer.SealAsync(
            db, app.Services.GetRequiredService<TotpSecretProtector>(), app.Services.GetRequiredService<ILogger<AuthService>>(), default);
    }
    catch (Exception ex) when (ex is Npgsql.PostgresException or Npgsql.NpgsqlException or InvalidOperationException)
    {
        app.Logger.LogWarning(ex, "TOTP secrets were not re-sealed at startup; they are re-sealed on their next use (ADR-0085)");
    }
}

public partial class Program;
