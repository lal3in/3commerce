using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.CookiePolicy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ThreeCommerce.BuildingBlocks.Observability.WebSecurity;

namespace ThreeCommerce.Gateway.Tests;

/// <summary>
/// Browser security headers + the host cookie policy (audit B3 / F-G, ADR-0082) — the .NET half; the storefront half is
/// pinned by the security-headers Playwright spec.
/// </summary>
public class SecurityHeadersTests
{
    [Fact]
    public async Task Every_gateway_response_carries_the_baseline_headers_and_an_allow_nothing_csp()
    {
        using var gateway = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("RateLimiting:Backend", "InMemory");
            b.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "");
        });
        var client = gateway.CreateClient();

        // A short-circuit (health) and a refused internal path both carry them — the middleware runs first.
        foreach (var path in new[] { "/health", "/api/identity/internal/introspection" })
        {
            var response = await client.GetAsync(path);
            Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
            Assert.Equal("strict-origin-when-cross-origin", Header(response, "Referrer-Policy"));
            Assert.Equal("DENY", Header(response, "X-Frame-Options"));
            Assert.Contains("camera=()", Header(response, "Permissions-Policy"));
            var csp = Header(response, "Content-Security-Policy");
            Assert.Contains("default-src 'none'", csp);
            Assert.Contains("frame-ancestors 'none'", csp);
            // Development host over plain http: never HSTS.
            Assert.False(response.Headers.Contains("Strict-Transport-Security"));
        }
    }

    [Theory]
    [InlineData(false, "https", null, true)]   // production, TLS terminated upstream (X-Forwarded-Proto)
    [InlineData(false, "https,http", null, true)] // the FIRST hop is the client's
    [InlineData(false, null, "https", true)]   // production, TLS straight to us
    [InlineData(false, null, "http", false)]   // production over plain http: a browser would ignore it anyway
    [InlineData(false, "http", "https", false)]
    [InlineData(true, "https", "https", false)] // Development: never (a cached localhost policy breaks every port)
    public void Hsts_only_in_production_and_only_over_https(bool development, string? forwardedProto, string? scheme, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme ?? "http";
        context.Request.Host = new HostString("admin.example.com");
        if (forwardedProto is not null)
        {
            context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
        }

        SecurityHeaders.Apply(context, SecurityHeaderProfile.BlazorServer, development);

        Assert.Equal(expected, context.Response.Headers.ContainsKey("Strict-Transport-Security"));
        if (expected)
        {
            Assert.Equal("max-age=31536000; includeSubDomains", context.Response.Headers.StrictTransportSecurity.ToString());
        }
    }

    [Fact]
    public void Blazor_csp_allows_its_own_circuit_websocket_and_no_inline_script()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("admin.example.com");
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        SecurityHeaders.Apply(context, SecurityHeaderProfile.BlazorServer, development: false);

        var csp = context.Response.Headers.ContentSecurityPolicy.ToString();
        Assert.Contains("connect-src 'self' wss://admin.example.com", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("object-src 'none'", csp);
        var scriptSrc = Regex.Match(csp, "script-src ([^;]+)").Groups[1].Value;
        Assert.DoesNotContain("'unsafe-inline'", scriptSrc);
        Assert.DoesNotContain("'unsafe-eval'", scriptSrc);
    }

    [Fact]
    public void A_header_the_endpoint_already_set_wins()
    {
        var context = new DefaultHttpContext();
        context.Response.Headers["Referrer-Policy"] = "no-referrer";

        SecurityHeaders.Apply(context, SecurityHeaderProfile.Api, development: true);

        Assert.Equal("no-referrer", context.Response.Headers["Referrer-Policy"].ToString());
    }

    [Fact]
    public void Antiforgerys_SAMEORIGIN_never_weakens_the_frame_policy()
    {
        // ASP.NET antiforgery writes X-Frame-Options: SAMEORIGIN with every token it issues (each Blazor form page).
        var context = new DefaultHttpContext();
        context.Response.Headers.XFrameOptions = "SAMEORIGIN";

        SecurityHeaders.Apply(context, SecurityHeaderProfile.BlazorServer, development: true);

        Assert.Equal("DENY", context.Response.Headers.XFrameOptions.ToString());
    }

    /// <summary>
    /// The Admin's inline image fallback is allowed BY HASH: if someone edits the attribute text in a .razor file, the
    /// hash in SecurityHeaders must change with it, or the browser silently stops running the fallback.
    /// </summary>
    [Fact]
    public void The_admin_image_fallback_handler_hash_matches_every_inline_onerror_in_the_admin()
    {
        var root = RepoRoot();
        var handlers = Directory.EnumerateFiles(Path.Combine(root, "src", "Admin", "Components"), "*.razor", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "src", "SupplierPortal", "Components"), "*.razor", SearchOption.AllDirectories))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "\\son(?:error|load|click|change|submit|input)=\"([^\"]*)\"").Select(m => m.Groups[1].Value))
            .Distinct()
            .ToList();

        Assert.NotEmpty(handlers);
        foreach (var handler in handlers)
        {
            var hash = $"'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(handler)))}'";
            Assert.Equal(SecurityHeaders.ImageFallbackHandlerHash, hash);
        }
    }

    [Theory]
    [InlineData("Production", null, CookieSecurePolicy.Always)]
    [InlineData("Staging", null, CookieSecurePolicy.Always)]
    [InlineData("Development", null, CookieSecurePolicy.SameAsRequest)]
    [InlineData("Production", "false", CookieSecurePolicy.SameAsRequest)]
    [InlineData("Development", "true", CookieSecurePolicy.Always)]
    public void Cookies_are_secure_everywhere_but_development_unless_overridden(string environment, string? setting, CookieSecurePolicy expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(setting is null ? [] : [new KeyValuePair<string, string?>("Cookies:Secure", setting)])
            .Build();
        Assert.Equal(expected, CookieSecurity.SecurePolicy(config, new Env(environment)));
    }

    /// <summary>
    /// The production hop is plain http (TLS ends at the ingress): a cookie an endpoint writes with Secure=false — exactly
    /// what Identity's former Secure=IsHttps produced there — still leaves Secure, and SameSite is at least Lax.
    /// </summary>
    [Fact]
    public async Task Behind_tls_termination_a_production_host_still_marks_cookies_secure()
    {
        using var host = await CookieHost("Production");
        var response = await host.GetTestClient().GetAsync("/set");

        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("3c_session=t", setCookie);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_development_host_over_http_keeps_the_cookie_usable_on_plain_http()
    {
        using var host = await CookieHost("Development");
        var response = await host.GetTestClient().GetAsync("/set");

        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.DoesNotContain("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<IHost> CookieHost(string environment)
    {
        var host = new HostBuilder()
            .UseEnvironment(environment)
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices((ctx, services) =>
                {
                    services.AddRouting();
                    services.AddCookieSecurity(ctx.Configuration, ctx.HostingEnvironment);
                })
                .Configure(app =>
                {
                    app.UseCookieSecurity();
                    app.Run(context =>
                    {
                        // SameSite deliberately unset: the policy floors it at Lax.
                        context.Response.Cookies.Append("3c_session", "t", new CookieOptions { HttpOnly = true, Secure = false, SameSite = SameSiteMode.Unspecified, Path = "/" });
                        return Task.CompletedTask;
                    });
                }))
            .Build();
        await host.StartAsync();
        return host;
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : string.Empty;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "3commerce.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("3commerce.sln not found above the test output");
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
