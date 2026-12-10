using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Localization;
using ThreeCommerce.Admin;
using ThreeCommerce.Admin.Components;
using ThreeCommerce.Admin.Services;
using ThreeCommerce.BuildingBlocks.Observability;
using ThreeCommerce.BuildingBlocks.Observability.Blazor;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;
using ThreeCommerce.BuildingBlocks.Observability.WebSecurity;

var builder = WebApplication.CreateBuilder(args);
// Containerized launch: load host wiring without coupling to ASPNETCORE_ENVIRONMENT (see ContainerConfig).
if (string.Equals(Environment.GetEnvironmentVariable("USE_CONTAINER_CONFIG"), "true", StringComparison.OrdinalIgnoreCase))
    builder.Configuration.AddJsonFile("appsettings.Container.json", optional: true, reloadOnChange: false);

// Traces/metrics/logs with the ADR-0064 release identity (audit P1-4) + circuit lifecycle logs with tenant/user ids.
// Light helper: no MassTransit/EF. Operator actions become one trace admin → gateway → services.
builder.AddBlazorServerTelemetry("admin");
// Heartbeat gauge service_health_ready (no checks here: always 1 while the process runs) — the "Service down" alert (ADR-0089).
builder.Services.AddHealthMetrics();

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// i18n (i18n_2): all admin UI text comes from Resources/SharedResource[.<culture>].resx via
// IStringLocalizer<SharedResource> (injected as `L` in _Imports.razor). English is the neutral base.
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

// The operator's UI language is a per-session choice held in the culture cookie — NOT derived from the
// browser's Accept-Language, and NOT tied to currency/tax/financial config. Hence the cookie provider is the
// ONLY provider: everyone starts in English and stays there until they pick a language in the switcher.
// AdminCultures.Supported is discovered from the satellite assemblies, so a new .<culture>.resx is picked up
// here with no code change.
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    string[] cultures = [.. AdminCultures.Supported.Select(c => c.Name)];
    options.SetDefaultCulture(AdminCultures.Default)
        .AddSupportedCultures(cultures)
        .AddSupportedUICultures(cultures);
    options.RequestCultureProviders = [new CookieRequestCultureProvider()];
});

// Local cookie auth for the admin app itself; the gateway session token is stored as a claim
// and forwarded to the gateway by GatewayClient (ADR-0019). The cookie never outlives the Identity session: re-checked
// against Identity per request (cached ≤ 60 s), 12-hour sliding idle timeout, revoked at sign-out (ADR-0084).
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddPortalSessionCookie();
builder.Services.AddAuthorization(options =>
    options.AddPolicy("admin", p => p.RequireRole("admin")));
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddHttpClient("gateway", c =>
    c.BaseAddress = new Uri(builder.Configuration["Gateway:BaseUrl"] ?? "http://localhost:8080"));
builder.Services.AddScoped<StepUpPrompt>(); // the circuit's step-up MFA dialog state (ADR-0085)
builder.Services.AddScoped<GatewayClient>();
// The operator's effective permissions, once per circuit — hides actions they can't take (advisory, ADR-0025).
builder.Services.AddScoped<AdminPermissions>();
// Mission-control live bus stats (def_6): RabbitMQ management API, read-only + best-effort.
builder.Services.AddHttpClient("rabbitmq-mgmt", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["MessageBus:ManagementUrl"] ?? "http://localhost:15672");
    c.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddScoped<BusStatsService>();
// Mission-control observability stats: Loki/Tempo/Mimir HTTP APIs, read-only + best-effort.
// Short timeouts so a dead backend degrades its tiles instead of stalling the dashboard.
builder.Services.AddHttpClient("loki", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Observability:LokiUrl"] ?? "http://localhost:3100");
    c.Timeout = TimeSpan.FromSeconds(3);
});
builder.Services.AddHttpClient("tempo", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Observability:TempoUrl"] ?? "http://localhost:3200");
    c.Timeout = TimeSpan.FromSeconds(3);
});
builder.Services.AddHttpClient("mimir", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Observability:MimirUrl"] ?? "http://localhost:9009");
    c.Timeout = TimeSpan.FromSeconds(3);
});
builder.Services.AddScoped<ObservabilityStatsService>();
builder.Services.AddHttpContextAccessor();

// The operator's real address on sign-in (ADR-0081): X-Forwarded-For only from ForwardedHeaders:* proxies, then the
// gateway login/MFA calls carry it as a signed pair — otherwise everyone signing in shares this server's auth window.
builder.AddClientIpSigning();

// Every cookie (sign-in ticket, antiforgery, culture) Secure outside Development, SameSite ≥ Lax (ADR-0082).
builder.Services.AddCookieSecurity(builder.Configuration, builder.Environment);

// Admin:AllowedIPs fails closed outside Development; '*' opens it deliberately (ADR-0084).
var allowlist = AdminIpAllowlist.Register(builder);

var app = builder.Build();
allowlist.LogPolicy(app.Logger);
// Baseline browser headers + the Blazor Server CSP on every response, health probe included (ADR-0082).
app.UseSecurityHeaders(SecurityHeaderProfile.BlazorServer);
app.UseTrustedForwardedHeaders();
app.UseCookieSecurity();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

// Container liveness probe — terminal + before the IP allowlist so internal healthchecks pass.
app.Use(async (context, next) =>
{
    if (string.Equals(context.Request.Path.Value, "/health", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        await context.Response.WriteAsync("ok");
        return;
    }

    await next();
});

app.UseMiddleware<IpAllowlistMiddleware>(); // network posture, before auth
app.UseStaticFiles();

// Reads the culture cookie and sets CurrentCulture/CurrentUICulture for the request — including the request
// that opens a Blazor circuit, which is where an interactive page's IStringLocalizer picks its language up.
// Must run before the components (and before the /culture/set endpoint's redirect lands back here).
app.UseRequestLocalization();

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapLoginEndpoints();
app.MapCultureEndpoints();
app.MapSupportAttachmentProxy();
// Blazor's own `frame-ancestors 'self'` CSP header is switched off: SecurityHeaders owns the WHOLE policy (incl.
// frame-ancestors 'none'), and a CSP already on the response would otherwise keep ours off it (ADR-0082).
app.MapRazorComponents<App>().AddInteractiveServerRenderMode(o => o.ContentSecurityFrameAncestorsPolicy = null);

app.Run();
