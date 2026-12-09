using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ThreeCommerce.BuildingBlocks.Observability.WebSecurity;

/// <summary>Which browser policy a host serves (ADR-0082).</summary>
public enum SecurityHeaderProfile
{
    /// <summary>A JSON/API origin (the gateway): nothing on it is a page, so the CSP allows nothing at all.</summary>
    Api = 1,

    /// <summary>A Blazor Server app (Admin, Supplier Portal): own scripts, a websocket back to itself, inline styles.</summary>
    BlazorServer = 2,
}

/// <summary>
/// Baseline browser security headers (audit B3 / F-G, ADR-0082) — the .NET half of the policy the storefront writes in
/// <c>lib/security-headers.ts</c>. Every response gets nosniff, Referrer-Policy, X-Frame-Options DENY + CSP
/// <c>frame-ancestors 'none'</c>, a minimal Permissions-Policy, and — outside Development, when the request reached
/// our edge over https (directly or per X-Forwarded-Proto from the TLS terminator) — HSTS (a year, subdomains, no
/// preload). A header an endpoint already set is left alone — except X-Frame-Options, which is always DENY.
/// </summary>
public static class SecurityHeaders
{
    public const string HstsValue = "max-age=31536000; includeSubDomains";
    public const string ReferrerPolicy = "strict-origin-when-cross-origin";
    public const string PermissionsPolicy = "camera=(), microphone=(), geolocation=(), usb=(), payment=()";

    /// <summary>
    /// The Admin's image fallback: a plain-HTML <c>onerror</c> attribute (Catalog list + ImageInput, fe_audit_4) that
    /// swaps a dead remote image for the bundled placeholder. Allowed by hash ('unsafe-hashes'), so no other inline
    /// handler — and no inline script at all — can run. Changing the attribute text means changing this hash.
    /// </summary>
    public const string ImageFallbackHandlerHash = "'sha256-1TV6HvSUq6oGALm71gsK2DvYLivu3CTNLEN5wCpMidU='";

    /// <summary>The Content-Security-Policy for a profile. <paramref name="websocketOrigin"/> = the Blazor circuit's own origin.</summary>
    public static string ContentSecurityPolicy(SecurityHeaderProfile profile, string? websocketOrigin = null) => profile switch
    {
        SecurityHeaderProfile.Api => "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'",
        SecurityHeaderProfile.BlazorServer => string.Join("; ",
            "default-src 'self'",
            // blazor.web.js from our own origin; Blazor Server needs no eval and no inline script.
            $"script-src 'self' 'unsafe-hashes' {ImageFallbackHandlerHash}",
            // Component style="…" attributes + the reconnect UI Blazor injects.
            "style-src 'self' 'unsafe-inline'",
            // Product imagery comes from any https host (catalog importers) — plus the bundled placeholder.
            "img-src 'self' data: https:",
            "font-src 'self' data:",
            // The SignalR circuit: a websocket back to THIS origin ('self' alone misses ws/wss in older engines).
            $"connect-src 'self'{(string.IsNullOrEmpty(websocketOrigin) ? string.Empty : " " + websocketOrigin)}",
            "object-src 'none'",
            "base-uri 'self'",
            "form-action 'self'",
            "frame-ancestors 'none'"),
        _ => throw new ArgumentOutOfRangeException(nameof(profile)),
    };

    /// <summary>True when the request reached our edge over https: the first X-Forwarded-Proto hop, else the connection.</summary>
    public static bool ArrivedOverHttps(HttpRequest request)
    {
        var forwarded = request.Headers["X-Forwarded-Proto"].ToString();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            return string.Equals(forwarded.Split(',')[0].Trim(), "https", StringComparison.OrdinalIgnoreCase);
        }

        return request.IsHttps;
    }

    /// <summary>Adds the headers to every response. Register it first, so short-circuited responses carry them too.</summary>
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app, SecurityHeaderProfile profile)
    {
        var development = app.ApplicationServices.GetRequiredService<IHostEnvironment>().IsDevelopment();
        return app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                Apply(context, profile, development);
                return Task.CompletedTask;
            });
            await next();
        });
    }

    /// <summary>Writes the headers onto <paramref name="context"/>'s response (public so the unit lane can pin it).</summary>
    public static void Apply(HttpContext context, SecurityHeaderProfile profile, bool development)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        var https = ArrivedOverHttps(request);
        var websocketOrigin = profile == SecurityHeaderProfile.BlazorServer && request.Host.HasValue
            ? $"{(https ? "wss" : "ws")}://{request.Host.Value}"
            : null;

        headers.TryAdd("X-Content-Type-Options", "nosniff");
        headers.TryAdd("Referrer-Policy", ReferrerPolicy);
        // Always DENY, overwriting: ASP.NET antiforgery writes its own X-Frame-Options: SAMEORIGIN whenever it issues a
        // token (every Blazor form page), which would contradict frame-ancestors 'none' below.
        headers.XFrameOptions = "DENY";
        headers.TryAdd("Permissions-Policy", PermissionsPolicy);
        headers.TryAdd("Content-Security-Policy", ContentSecurityPolicy(profile, websocketOrigin));
        if (!development && https)
        {
            headers.TryAdd("Strict-Transport-Security", HstsValue);
        }
    }
}
