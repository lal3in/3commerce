using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.CookiePolicy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ThreeCommerce.BuildingBlocks.Observability.WebSecurity;

/// <summary>
/// One cookie policy for every cookie a host sets (audit B3 / F-G, ADR-0082): <c>Secure</c> ALWAYS outside
/// Development — TLS is terminated upstream (ingress / load balancer), so <c>Request.IsHttps</c> is false on the
/// production hop and a <c>Secure = IsHttps</c> cookie went out without the flag. In Development the flag follows the
/// request (plain-http bare-run keeps working). <c>Cookies:Secure</c> (bool) overrides the default either way — only
/// for a deliberately plain-http deployment on a non-local host. SameSite is at least Lax.
/// </summary>
/// <remarks>
/// Applied through ASP.NET's <see cref="CookiePolicyOptions"/>, which wraps <c>Response.Cookies</c>: every Append —
/// endpoint cookies (Identity's 3c_session, Ordering's 3c_cart), cookie-auth tickets, antiforgery, the culture cookie —
/// is upgraded, never downgraded. Call <see cref="UseCookieSecurity"/> before anything that writes a cookie.
/// </remarks>
public static class CookieSecurity
{
    public const string SectionName = "Cookies";

    /// <summary><see cref="CookieSecurePolicy.Always"/> unless Development (or <c>Cookies:Secure=false</c>).</summary>
    public static CookieSecurePolicy SecurePolicy(IConfiguration configuration, IHostEnvironment environment) =>
        configuration.GetValue<bool?>($"{SectionName}:Secure") ?? !environment.IsDevelopment()
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;

    public static IServiceCollection AddCookieSecurity(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var secure = SecurePolicy(configuration, environment);
        services.Configure<CookiePolicyOptions>(options =>
        {
            options.Secure = secure;
            options.MinimumSameSitePolicy = SameSiteMode.Lax;
        });
        return services;
    }

    public static IApplicationBuilder UseCookieSecurity(this IApplicationBuilder app) => app.UseCookiePolicy();
}
