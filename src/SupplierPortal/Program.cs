using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Options;
using ThreeCommerce.BuildingBlocks.Observability;
using ThreeCommerce.BuildingBlocks.Observability.Blazor;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;
using ThreeCommerce.BuildingBlocks.Observability.WebSecurity;
using ThreeCommerce.SupplierPortal.Components;
using ThreeCommerce.SupplierPortal.Services;

var builder = WebApplication.CreateBuilder(args);
if (string.Equals(Environment.GetEnvironmentVariable("USE_CONTAINER_CONFIG"), "true", StringComparison.OrdinalIgnoreCase))
{
    builder.Configuration.AddJsonFile("appsettings.Container.json", optional: true, reloadOnChange: false);
}

// Session language: resx-backed strings (Resources/SharedResource[.<culture>].resx), culture chosen
// per supplier session by the culture cookie. Adding a language = drop a new .<culture>.resx in and
// list the culture code under Localization:SupportedCultures — no code change here.
var (defaultCulture, supportedCultures) = CultureEndpoints.ReadLocalizationConfig(builder.Configuration);
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.SetDefaultCulture(defaultCulture)
        .AddSupportedCultures(supportedCultures)
        .AddSupportedUICultures(supportedCultures);

    // Cookie only: the browser's Accept-Language must not override the portal default (English) —
    // the supplier picks the language explicitly via the switcher.
    options.RequestCultureProviders = [new CookieRequestCultureProvider()];
});

// Traces/metrics/logs with the ADR-0064 release identity (audit P1-4) + circuit lifecycle logs with tenant/user ids.
// Light helper: no MassTransit/EF. Supplier actions become one trace portal → gateway → services.
builder.AddBlazorServerTelemetry("supplier-portal");
// Heartbeat gauge service_health_ready (no checks here: always 1 while the process runs) — the "Service down" alert (ADR-0089).
builder.Services.AddHealthMetrics();

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
// The cookie carries the Identity session token and never outlives it: re-checked against Identity per request
// (cached ≤ 60 s), 12-hour sliding idle timeout, revoked at sign-out (ADR-0084).
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddPortalSessionCookie();
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddHttpClient("gateway", c =>
    c.BaseAddress = new Uri(builder.Configuration["Gateway:BaseUrl"] ?? "http://localhost:8080"));
builder.Services.AddScoped<SupplierGatewayClient>();
builder.Services.AddHttpContextAccessor();

// The operator's real address on sign-in (ADR-0081): X-Forwarded-For only from ForwardedHeaders:* proxies, then the
// gateway login/MFA calls carry it as a signed pair — otherwise everyone signing in shares this server's auth window.
builder.AddClientIpSigning();

// Every cookie (sign-in ticket, antiforgery, culture) Secure outside Development, SameSite ≥ Lax (ADR-0082).
builder.Services.AddCookieSecurity(builder.Configuration, builder.Environment);

var app = builder.Build();
// Baseline browser headers + the Blazor Server CSP on every response, health probe included (ADR-0082).
app.UseSecurityHeaders(SecurityHeaderProfile.BlazorServer);
app.UseTrustedForwardedHeaders();
app.UseCookieSecurity();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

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

// Ahead of routing/components so every rendered component sees the session culture; behind the
// /health short-circuit so probes skip it.
app.UseRequestLocalization(app.Services.GetRequiredService<IOptions<RequestLocalizationOptions>>().Value);

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
// After authentication: a token issued to a signed-in supplier (the sign-out form) validates against that user.
app.UseAntiforgery();

app.MapCultureEndpoints();
app.MapLoginEndpoints();
// Blazor's own `frame-ancestors 'self'` CSP header is switched off: SecurityHeaders owns the WHOLE policy (incl.
// frame-ancestors 'none'), and a CSP already on the response would otherwise keep ours off it (ADR-0082).
app.MapRazorComponents<App>().AddInteractiveServerRenderMode(o => o.ContentSecurityFrameAncestorsPolicy = null);

app.Run();
