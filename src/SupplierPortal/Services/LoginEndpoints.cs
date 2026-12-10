using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using ThreeCommerce.BuildingBlocks.Observability.Blazor;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;

namespace ThreeCommerce.SupplierPortal.Services;

/// <summary>
/// The supplier's sign-in, sign-out and forced password change (ADR-0084). Each handler binds
/// <see cref="IFormCollection"/>, which opts it into minimal-API antiforgery validation: a post without the form's
/// <c>&lt;AntiforgeryToken /&gt;</c> is a 400 (audit F-L).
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
        IFormCollection form, HttpContext http, IHttpClientFactory factory, ClientIpSigner clientIp)
    {
        var email = form["email"].ToString();
        var password = form["password"].ToString();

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

        // Operator-reset password (audit F-O): the session holds no claims until a new password is chosen.
        var body = await login.Content.ReadFromJsonAsync<LoginBody>();
        if (body?.PasswordChangeRequired == true)
        {
            PortalSession.StartPasswordChange(http, token, email);
            return Results.Redirect("/change-password");
        }

        return await CompleteSignInAsync(http, client, token, email);
    }

    private static async Task<IResult> ChangePassword(
        IFormCollection form, HttpContext http, IHttpClientFactory factory, ClientIpSigner clientIp)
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
            ? await CompleteSignInAsync(http, client, pending.Token, pending.Email)
            : Results.Redirect("/login?error=4");
    }

    private static async Task<IResult> Logout(
        IFormCollection form, HttpContext http, IHttpClientFactory factory, ILogger<SupplierLogin> logger)
    {
        // Revoke the Identity session behind the cookie — the token must not outlive the sign-out (audit F-L).
        await PortalSession.SignOutAsync(http, factory.CreateClient("gateway"), logger);
        return Results.Redirect("/login");
    }

    private static async Task<IResult> CompleteSignInAsync(HttpContext http, HttpClient client, string token, string email)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, email),
            new(SupplierGatewayClient.SessionClaim, token),
        };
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
    public sealed class SupplierLogin;
}
