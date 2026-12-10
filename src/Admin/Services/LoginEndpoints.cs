using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using ThreeCommerce.BuildingBlocks.Observability.Blazor;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;

namespace ThreeCommerce.Admin.Services;

/// <summary>
/// The admin's sign-in, sign-out and forced password change (ADR-0019, ADR-0084). Plain form posts — a SignalR circuit
/// can't set the auth cookie. Each handler binds <see cref="IFormCollection"/>, which opts it into minimal-API
/// antiforgery validation (<c>app.UseAntiforgery</c>): a post without the form's <c>&lt;AntiforgeryToken /&gt;</c> is a
/// 400 — no login CSRF, no forced sign-out (audit F-L).
/// </summary>
public static partial class LoginEndpoints
{
    public static void MapLoginEndpoints(this WebApplication app)
    {
        app.MapPost("/auth/login", Login);
        app.MapPost("/auth/change-password", ChangePassword);
        app.MapPost("/auth/logout", Logout);
    }

    private static async Task<IResult> Login(
        IFormCollection form, HttpContext http, IHttpClientFactory factory, ClientIpSigner clientIp, ILogger<AdminLogin> logger)
    {
        var email = form["email"].ToString();
        var password = form["password"].ToString();
        var mfaCode = form["code"].ToString();

        var client = factory.CreateClient("gateway");
        using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/api/identity/login")
        {
            Content = JsonContent.Create(new { email, password }),
        };
        clientIp.Stamp(loginRequest, http); // per-operator auth window at the gateway (ADR-0081)
        var login = await client.SendAsync(loginRequest);
        var token = SessionCookie().Match(login.Headers.TryGetValues("Set-Cookie", out var c) ? string.Join(";", c) : "").Groups[1].Value;
        if (!login.IsSuccessStatusCode || string.IsNullOrEmpty(token))
        {
            return Results.Redirect("/login?error=1");
        }

        // MFA-enrolled account: the session is pending until the challenge passes (mt6_10).
        var body = await login.Content.ReadFromJsonAsync<LoginBody>();
        if (body?.MfaRequired == true)
        {
            using var challenge = new HttpRequestMessage(HttpMethod.Post, "/api/identity/mfa/challenge")
            {
                Content = JsonContent.Create(new { code = mfaCode }),
            };
            challenge.Headers.Add("Cookie", $"3c_session={token}");
            clientIp.Stamp(challenge, http);
            var challenged = string.IsNullOrWhiteSpace(mfaCode) ? null : await client.SendAsync(challenge);
            if (challenged is not { IsSuccessStatusCode: true })
            {
                await PortalSession.RevokeAsync(client, token, logger, http.RequestAborted);
                return Results.Redirect("/login?error=3"); // code missing or wrong
            }
        }

        // Operator-reset password (audit F-O): the session holds no claims until a new password is chosen.
        if (body?.PasswordChangeRequired == true)
        {
            PortalSession.StartPasswordChange(http, token, email);
            return Results.Redirect("/change-password");
        }

        return await CompleteSignInAsync(http, client, token, email, logger);
    }

    private static async Task<IResult> ChangePassword(
        IFormCollection form, HttpContext http, IHttpClientFactory factory, ClientIpSigner clientIp, ILogger<AdminLogin> logger)
    {
        if (PortalSession.PendingPasswordChange(http) is not { } pending)
        {
            return Results.Redirect("/login?error=4"); // nothing parked, or it expired: sign in again
        }

        var newPassword = form["newPassword"].ToString();
        if (newPassword != form["confirmPassword"].ToString())
        {
            return Results.Redirect("/change-password?error=mismatch");
        }

        var client = factory.CreateClient("gateway");
        var status = await PortalSession.ChangePasswordAsync(
            client, pending.Token, form["currentPassword"].ToString(), newPassword, r => clientIp.Stamp(r, http), http.RequestAborted);
        if (status == HttpStatusCode.BadRequest)
        {
            return Results.Redirect("/change-password?error=rejected");
        }

        PortalSession.EndPasswordChange(http);
        return status == HttpStatusCode.OK
            ? await CompleteSignInAsync(http, client, pending.Token, pending.Email, logger)
            : Results.Redirect("/login?error=4");
    }

    private static async Task<IResult> Logout(IFormCollection form, HttpContext http, IHttpClientFactory factory, ILogger<AdminLogin> logger)
    {
        // Revoke the Identity session behind the cookie — the token must not outlive the sign-out (audit F-L).
        await PortalSession.SignOutAsync(http, factory.CreateClient("gateway"), logger);
        return Results.Redirect("/login");
    }

    private static async Task<IResult> CompleteSignInAsync(HttpContext http, HttpClient client, string token, string email, ILogger logger)
    {
        // Verify admin role by probing an admin-only endpoint (introspection is internal-only).
        using var probe = new HttpRequestMessage(HttpMethod.Get, "/api/payments/admin/xero/sync-runs");
        probe.Headers.Add("Cookie", $"3c_session={token}");
        var probeResult = await client.SendAsync(probe);
        if (!probeResult.IsSuccessStatusCode)
        {
            // Not an admin: the session this sign-in opened is of no use here — end it.
            await PortalSession.RevokeAsync(client, token, logger, http.RequestAborted);
            return Results.Redirect("/login?error=2");
        }

        var claims = new List<Claim> { new(ClaimTypes.Name, email), new(ClaimTypes.Role, "admin"), new(GatewayClient.SessionClaim, token) };
        // Opaque user + tenant ids for the circuit telemetry (audit P1-4) — best effort, never blocks sign-in.
        claims.AddRange(await TelemetryClaims.FetchAsync(client, $"3c_session={token}", http.RequestAborted));
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Results.Redirect("/");
    }

    [GeneratedRegex("3c_session=([^;]+)")]
    private static partial Regex SessionCookie();

    private sealed record LoginBody(string? Message, bool MfaRequired, bool PasswordChangeRequired);

    /// <summary>Logger category for the sign-in endpoints.</summary>
    public sealed class AdminLogin;
}
