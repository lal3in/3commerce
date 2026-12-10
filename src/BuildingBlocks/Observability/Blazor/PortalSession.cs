using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ThreeCommerce.BuildingBlocks.Observability.Blazor;

/// <summary>
/// The Admin and Supplier Portal sign-in cookie is only a carrier for the Identity session token (claim
/// <see cref="SessionClaim"/>) — so the portal session must never outlive the Identity one (audit F-L, ADR-0084):
/// <list type="bullet">
/// <item>sign-out revokes the Identity session through the gateway (<see cref="RevokeAsync"/>) before the local cookie goes;</item>
/// <item>every request re-checks the token against Identity (<c>GET /api/identity/session</c> through the gateway), cached
/// per token for at most <see cref="ValidationCacheTtl"/> like the gateway's introspection cache — a revoked, expired or
/// operator-reset session signs the portal out on the next request;</item>
/// <item>the local ticket idles out after <see cref="IdleTimeout"/> (sliding) instead of the 14-day default;</item>
/// <item>an operator-reset password parks the fresh token in a short-lived, Data-Protection-sealed cookie
/// (<see cref="PasswordChangeCookie"/>) until the forced change succeeds — the session holds no claims until then.</item>
/// </list>
/// Plumbing only: no domain logic (AGENTS.md boundary).
/// </summary>
public static class PortalSession
{
    /// <summary>The claim in the portal cookie that carries the Identity session token (both portals use this name).</summary>
    public const string SessionClaim = "3c_session";

    public const string SessionPath = "/api/identity/session";
    public const string LogoutPath = "/api/identity/logout";
    public const string PasswordPath = "/api/identity/password";

    /// <summary>The pending forced-password-change cookie (HttpOnly, sealed, <see cref="PasswordChangeLifetime"/>).</summary>
    public const string PasswordChangeCookie = "3c_pwchange";

    public static readonly TimeSpan ValidationCacheTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromHours(12);
    public static readonly TimeSpan PasswordChangeLifetime = TimeSpan.FromMinutes(10);

    private const string GatewayClientName = "gateway";
    private const string ProtectorPurpose = "3commerce.portal.password-change.v1";

    /// <summary>
    /// The cookie scheme both portals use: login path, a 12-hour sliding idle timeout and the per-request Identity
    /// re-check. Call instead of a bare <c>AddCookie</c>.
    /// </summary>
    public static AuthenticationBuilder AddPortalSessionCookie(this AuthenticationBuilder builder, string loginPath = "/login")
    {
        builder.Services.AddMemoryCache();
        return builder.AddCookie(options =>
        {
            options.LoginPath = loginPath;
            options.ExpireTimeSpan = IdleTimeout;
            options.SlidingExpiration = true;
            options.Events = new CookieAuthenticationEvents { OnValidatePrincipal = ValidatePrincipalAsync };
        });
    }

    /// <summary>The <c>OnValidatePrincipal</c> hook: reject (and drop) the ticket once Identity no longer knows the session.</summary>
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        var token = context.Principal?.FindFirstValue(SessionClaim);
        var services = context.HttpContext.RequestServices;
        var verdict = string.IsNullOrEmpty(token)
            ? SessionVerdict.Invalid
            : await CheckAsync(services, token, context.HttpContext.RequestAborted);
        if (verdict == SessionVerdict.Invalid)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    }

    public enum SessionVerdict
    {
        Valid,
        Invalid,

        /// <summary>The gateway could not answer (down, 5xx, timeout): keep the ticket — every gateway call needs a live
        /// session anyway, so this fails open only for the portal shell, never for data.</summary>
        Unknown,
    }

    /// <summary>Asks Identity whether <paramref name="token"/> is a live, fully authenticated session (cached ≤ 60 s).</summary>
    public static async Task<SessionVerdict> CheckAsync(IServiceProvider services, string token, CancellationToken ct)
    {
        var cache = services.GetRequiredService<IMemoryCache>();
        var key = "portal-session:" + Hash(token);
        if (cache.TryGetValue(key, out SessionVerdict cached))
        {
            return cached;
        }

        SessionVerdict verdict;
        try
        {
            var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(GatewayClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, SessionPath);
            request.Headers.Add("Cookie", $"3c_session={token}");
            using var response = await client.SendAsync(request, ct);
            verdict = response.StatusCode switch
            {
                _ when response.IsSuccessStatusCode => SessionVerdict.Valid,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => SessionVerdict.Invalid,
                _ => SessionVerdict.Unknown,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            verdict = SessionVerdict.Unknown;
        }

        if (verdict != SessionVerdict.Unknown)
        {
            cache.Set(key, verdict, ValidationCacheTtl);
        }

        return verdict;
    }

    /// <summary>Revokes the Identity session behind <paramref name="token"/> (best effort; logged when it fails).</summary>
    public static async Task RevokeAsync(HttpClient gateway, string? token, ILogger logger, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, LogoutPath);
            request.Headers.Add("Cookie", $"3c_session={token}");
            using var response = await gateway.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Identity logout answered {Status}; the portal cookie is cleared anyway", (int)response.StatusCode);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Identity logout failed; the portal cookie is cleared anyway");
        }
    }

    /// <summary>Signs out of the portal: revoke at Identity first, then drop the local cookie and the cached verdict.</summary>
    public static async Task SignOutAsync(HttpContext http, HttpClient gateway, ILogger logger)
    {
        var token = http.User.FindFirstValue(SessionClaim);
        await RevokeAsync(gateway, token, logger, http.RequestAborted);
        if (!string.IsNullOrEmpty(token))
        {
            http.RequestServices.GetRequiredService<IMemoryCache>().Remove("portal-session:" + Hash(token));
        }

        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    /// <summary>Parks a must-change session's token in the sealed, short-lived <see cref="PasswordChangeCookie"/>.</summary>
    public static void StartPasswordChange(HttpContext http, string token, string email)
    {
        var protector = Protector(http).ToTimeLimitedDataProtector();
        var sealedValue = protector.Protect($"{token}\n{email}", PasswordChangeLifetime);
        http.Response.Cookies.Append(PasswordChangeCookie, sealedValue, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            IsEssential = true,
            Path = "/",
            MaxAge = PasswordChangeLifetime,
        });
    }

    /// <summary>The parked token + email, or null when there is none (or it expired / was tampered with).</summary>
    public static (string Token, string Email)? PendingPasswordChange(HttpContext http)
    {
        if (!http.Request.Cookies.TryGetValue(PasswordChangeCookie, out var sealedValue) || string.IsNullOrEmpty(sealedValue))
        {
            return null;
        }

        try
        {
            var value = Protector(http).ToTimeLimitedDataProtector().Unprotect(sealedValue);
            var split = value.IndexOf('\n', StringComparison.Ordinal);
            return split <= 0 ? null : (value[..split], value[(split + 1)..]);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static void EndPasswordChange(HttpContext http) =>
        http.Response.Cookies.Delete(PasswordChangeCookie, new CookieOptions { Path = "/" });

    /// <summary>
    /// PUT /api/identity/password with the parked session: 200 = changed (the session now carries claims), 400 = the
    /// current password was wrong or unchanged / the new one too short, anything else = the session is gone.
    /// </summary>
    public static async Task<HttpStatusCode> ChangePasswordAsync(
        HttpClient gateway, string token, string currentPassword, string newPassword, Action<HttpRequestMessage>? stamp, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, PasswordPath)
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { currentPassword, newPassword }),
        };
        request.Headers.Add("Cookie", $"3c_session={token}");
        stamp?.Invoke(request);
        using var response = await gateway.SendAsync(request, ct);
        return response.StatusCode;
    }

    private static IDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(ProtectorPurpose);

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
