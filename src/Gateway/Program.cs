using System.Threading.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Redis;
using ThreeCommerce.BuildingBlocks.Observability;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;
using ThreeCommerce.BuildingBlocks.Observability.WebSecurity;
using ThreeCommerce.Gateway.Auth;
using ThreeCommerce.Gateway.RateLimiting;
using ThreeCommerce.Gateway.Tenancy;

var builder = WebApplication.CreateBuilder(args);
// Containerized launch: load host wiring without coupling to ASPNETCORE_ENVIRONMENT (see ContainerConfig).
if (string.Equals(Environment.GetEnvironmentVariable("USE_CONTAINER_CONFIG"), "true", StringComparison.OrdinalIgnoreCase))
    builder.Configuration.AddJsonFile("appsettings.Container.json", optional: true, reloadOnChange: false);

// The same telemetry as every service (audit P0-3): ADR-0064 release identity, HTTP in/out traces with exceptions
// recorded, RED + runtime + Redis fast-path metrics (rate-limit decisions, fallbacks — the redis-overview dashboard,
// ADR-0044), and OTLP LOGS, so YARP proxy errors, introspection failures and rate-limit decisions reach Loki.
builder.AddServiceTelemetry("gateway");
// Heartbeat gauge service_health_ready (no checks here: always 1 while the process runs) — the "Service down" alert (ADR-0089).
builder.Services.AddHealthMetrics();

// Gateway rate limiting (ADR-0044). Backend=Redis makes limits correct across replicas (the legacy
// in-process limiter gave each replica its own window). Auth endpoints get a tight per-IP window against
// credential stuffing; everything else is permissive. Partition + limits live in RateLimitPolicy so both
// backends agree. The Redis client degrades to a no-op when unconfigured, and the OnRedisOutage toggle
// decides fail-open vs fail-closed — see appsettings.json "RateLimiting".
builder.AddRedis();
builder.Services.Configure<RateLimitOptions>(builder.Configuration.GetSection("RateLimiting"));
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<RateLimitOptions>>().Value);
builder.Services.AddSingleton<IRateLimitStore, RedisRateLimitStore>();
builder.Services.AddSingleton(sp => RateLimitPolicy.CreateInProcessLimiter(sp.GetRequiredService<RateLimitOptions>()));

// Who the client is (ADR-0081, audit F-H/F-F): X-Forwarded-For only from the proxies ForwardedHeaders:* names (none on
// bare-run/compose — the loopback defaults are cleared), then a server-side caller's HMAC-signed client IP
// (storefront server actions, Admin / Supplier Portal sign-in) verified with ClientIp:SigningKey. Without either, the
// socket peer — so a browser can't choose its own rate-limit key by sending X-Forwarded-For.
builder.Services.AddTrustedForwardedHeaders(builder.Configuration);
var (clientIpKey, clientIpKeyStatus) = TrustedClientIp.ResolveKey(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(new ClientIpSigning(
    clientIpKey,
    TimeSpan.FromSeconds(builder.Configuration.GetValue<int?>(TrustedClientIp.SectionName + ":MaxAgeSeconds")
        ?? (int)TrustedClientIp.DefaultMaxAge.TotalSeconds)));
builder.Services.TryAddSingleton(TimeProvider.System);

builder.Services.Configure<StorefrontDomainOptions>(builder.Configuration.GetSection("Tenancy"));
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient("identity", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Identity:BaseUrl"] ?? "http://localhost:5101");
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddSingleton<InternalClaimsMinter>();

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

if (clientIpKey is null)
{
    // Not fatal: the gateway then keys every server-side caller on its own address (one shared window per storefront
    // server) — degraded, never spoofable. Logged so a deployment without the key is visible.
    app.Logger.LogWarning(
        "Signed client IPs are not trusted ({Status}): set ClientIp:SigningKey (shared with the storefront's CLIENT_IP_SIGNING_KEY) — ADR-0081",
        clientIpKeyStatus);
}

// Baseline browser headers on every gateway response, short-circuits (404s, 429s, health) included: nothing here is a
// page, so the CSP allows nothing and nothing may frame it (ADR-0082).
app.UseSecurityHeaders(SecurityHeaderProfile.Api);
app.UseTrustedForwardedHeaders();
app.UseMiddleware<ClientIpMiddleware>();

app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;

    // Gateway's own liveness probe (container healthcheck) — early + terminal, before auth.
    if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        await context.Response.WriteAsync("ok");
        return;
    }

    // Service health endpoints are internal-only: never proxy /api/{service}/health/*.
    if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
        && path.Contains("/health", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    // Service-to-service endpoints are internal-only too: never proxy /api/{service}/internal[/...]. Each route's
    // catch-all strips /api/{service}, so without this /api/identity/internal/introspection and
    // /api/identity/internal/authz/decide (the PDP) answered from the public origin. Matched on the segment right
    // after the service, so an ordinary path that merely contains "internal" elsewhere is untouched.
    var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (segments.Length >= 3
        && string.Equals(segments[0], "api", StringComparison.OrdinalIgnoreCase)
        && string.Equals(segments[2], "internal", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});

app.UseMiddleware<DomainResolutionMiddleware>();
app.UseMiddleware<DistributedRateLimitMiddleware>();
app.UseMiddleware<SessionAuthMiddleware>();
app.MapReverseProxy();

app.Run();

public partial class Program;
