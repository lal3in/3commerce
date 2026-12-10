using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using ThreeCommerce.Identity.Domain;

namespace ThreeCommerce.Identity.Api.Endpoints;

public static class AuthEndpoints
{
    public const string SessionCookieName = "3c_session";

    public static IEndpointRouteBuilder MapAuth(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/").WithTags("Auth");

        group.MapPost("/register", Register);
        group.MapPost("/convert-guest", ConvertGuest);
        group.MapPost("/login", Login);
        group.MapPost("/logout", Logout);
        group.MapPost("/verify-email", VerifyEmail);
        group.MapPost("/password-reset/request", RequestPasswordReset);
        group.MapPost("/password-reset/confirm", ConfirmPasswordReset);
        group.MapPut("/password", ChangePassword)
            .WithSummary("The signed-in user replaces their password (session cookie + the current password). Required after an operator reset — that session holds no claims until this succeeds; ends every other session (audit F-O).");
        group.MapGet("/session", GetSessionContext)
            .RequireAuthorization()
            .WithSummary("The signed-in principal's opaque ids (user + tenant) from the gateway's internal claims, for any role. Read once at sign-in by the Admin / Supplier Portal so their telemetry names the tenant and user without PII (audit P1-4).");

        return app;
    }

    /// <summary>202 in all cases — no user enumeration (ADR-0012).</summary>
    private static async Task<Accepted<MessageResponse>> Register(
        RegisterRequest request, IAuthService auth, CancellationToken cancellationToken)
    {
        await auth.RegisterAsync(request.Email, request.Password, request.ToProfile(), cancellationToken);
        return TypedResults.Accepted((string?)null,
            new MessageResponse("Check your inbox to verify your email address."));
    }

    /// <summary>
    /// Post-purchase guest -> account (FR-7). Same flow as register (202, no enumeration,
    /// verification email); on verification, prior guest orders with this email attach.
    /// </summary>
    private static async Task<Accepted<MessageResponse>> ConvertGuest(
        RegisterRequest request, IAuthService auth, CancellationToken cancellationToken)
    {
        await auth.RegisterAsync(request.Email, request.Password, request.ToProfile(), cancellationToken);
        return TypedResults.Accepted((string?)null,
            new MessageResponse("Account created. Verify your email and your order will appear in your history."));
    }

    private static async Task<Results<Ok<LoginResponse>, UnauthorizedHttpResult>> Login(
        LoginRequest request, IAuthService auth, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await auth.LoginAsync(request.Email, request.Password, cancellationToken);
        if (result is null)
        {
            return TypedResults.Unauthorized();
        }

        // Set even when MFA-pending: the pending session introspects to nothing (no claims anywhere),
        // and the same cookie is what POST /mfa/challenge completes.
        httpContext.Response.Cookies.Append(SessionCookieName, result.RawSessionToken, new CookieOptions
        {
            HttpOnly = true,
            // Secure comes from the host cookie policy (CookieSecurity, ADR-0082): ALWAYS outside Development — TLS
            // ends upstream, so Request.IsHttps is false here in production and must not decide it (audit F-G).
            SameSite = SameSiteMode.Lax,
            Expires = result.ExpiresAt,
            Path = "/",
        });

        return TypedResults.Ok(result.MfaPending
            ? new LoginResponse("Enter your authenticator code to finish signing in.", MfaRequired: true, result.PasswordChangeRequired)
            : result.PasswordChangeRequired
                ? new LoginResponse("Choose a new password to finish signing in.", MfaRequired: false, PasswordChangeRequired: true)
                : new LoginResponse("Logged in.", MfaRequired: false));
    }

    /// <summary>
    /// PUT /password — token-keyed like logout and the MFA challenge (a must-change session introspects to nothing, so
    /// the gateway mints no claims): 401 without a live, MFA-complete session; 400 validation problem for a wrong
    /// current password (counts toward the lockout) or an unchanged one.
    /// </summary>
    private static async Task<Results<Ok<MessageResponse>, ValidationProblem, UnauthorizedHttpResult>> ChangePassword(
        ChangePasswordRequest request, IAuthService auth, HttpContext httpContext, CancellationToken cancellationToken)
    {
        if (!httpContext.Request.Cookies.TryGetValue(SessionCookieName, out var token) || string.IsNullOrEmpty(token))
        {
            return TypedResults.Unauthorized();
        }

        return await auth.ChangePasswordAsync(token, request.CurrentPassword, request.NewPassword, cancellationToken) switch
        {
            PasswordChangeResult.Changed => TypedResults.Ok(new MessageResponse("Password changed. Every other session was signed out.")),
            PasswordChangeResult.WrongPassword => TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["currentPassword"] = ["The current password was not accepted."],
            }),
            PasswordChangeResult.SamePassword => TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["newPassword"] = ["Choose a password different from the current one."],
            }),
            _ => TypedResults.Unauthorized(),
        };
    }

    /// <summary>GET /session — public so the unit lane can pin it (opaque ids only, 401 without a subject).</summary>
    public static Results<Ok<SessionContextResponse>, UnauthorizedHttpResult> GetSessionContext(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue("sub"), out var userId)
            ? TypedResults.Ok(new SessionContextResponse(
                userId, Guid.TryParse(principal.FindFirstValue("tenant"), out var tenantId) ? tenantId : null))
            : TypedResults.Unauthorized();

    private static async Task<NoContent> Logout(
        IAuthService auth, HttpContext httpContext, CancellationToken cancellationToken)
    {
        if (httpContext.Request.Cookies.TryGetValue(SessionCookieName, out var token))
        {
            await auth.LogoutAsync(token, cancellationToken);
        }

        httpContext.Response.Cookies.Delete(SessionCookieName);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<MessageResponse>, BadRequest<MessageResponse>>> VerifyEmail(
        TokenRequest request, IAuthService auth, CancellationToken cancellationToken)
    {
        var ok = await auth.VerifyEmailAsync(request.Token, cancellationToken);
        return ok
            ? TypedResults.Ok(new MessageResponse("Email verified."))
            : TypedResults.BadRequest(new MessageResponse("Invalid or expired token."));
    }

    private static async Task<Accepted<MessageResponse>> RequestPasswordReset(
        EmailRequest request, IAuthService auth, CancellationToken cancellationToken)
    {
        await auth.RequestPasswordResetAsync(request.Email, cancellationToken);
        return TypedResults.Accepted((string?)null,
            new MessageResponse("If that address exists, a reset link is on its way."));
    }

    private static async Task<Results<Ok<MessageResponse>, BadRequest<MessageResponse>>> ConfirmPasswordReset(
        ResetConfirmRequest request, IAuthService auth, CancellationToken cancellationToken)
    {
        var ok = await auth.ConfirmPasswordResetAsync(request.Token, request.NewPassword, cancellationToken);
        return ok
            ? TypedResults.Ok(new MessageResponse("Password updated. All sessions were signed out."))
            : TypedResults.BadRequest(new MessageResponse("Invalid or expired token."));
    }
}

public record RegisterRequest(
    [property: Required, EmailAddress] string Email,
    [property: Required, MinLength(10), MaxLength(256)] string Password,
    // Structured member profile (mem_1). First/Last are the required legal name for a member account;
    // the rest are optional/compliance fields. Kept nullable so the API stays back-compatible.
    [property: MaxLength(20)] string? Title = null,
    [property: MaxLength(100)] string? FirstName = null,
    [property: MaxLength(100)] string? MiddleName = null,
    [property: MaxLength(100)] string? LastName = null,
    [property: MaxLength(100)] string? PreferredName = null,
    [property: MaxLength(32)] string? Phone = null,
    DateOnly? DateOfBirth = null,
    bool MarketingConsent = false)
{
    public MemberProfile ToProfile() =>
        new(Title, FirstName, MiddleName, LastName, PreferredName, Phone, DateOfBirth, MarketingConsent);
}

public record LoginRequest(
    [property: Required, EmailAddress] string Email,
    [property: Required] string Password);

public record TokenRequest([property: Required] string Token);

public record EmailRequest([property: Required, EmailAddress] string Email);

public record ResetConfirmRequest(
    [property: Required] string Token,
    [property: Required, MinLength(10), MaxLength(256)] string NewPassword);

public record MessageResponse(string Message);

/// <summary>
/// MfaRequired: password accepted but the session is pending POST /mfa/challenge. PasswordChangeRequired: an operator
/// reset the password — the session holds no claims until PUT /password (after the MFA challenge, when both apply).
/// </summary>
public record LoginResponse(string Message, bool MfaRequired, bool PasswordChangeRequired = false);

public record ChangePasswordRequest(
    [property: Required, MaxLength(256)] string CurrentPassword,
    [property: Required, MinLength(10), MaxLength(256)] string NewPassword);

/// <summary>Opaque ids only — never the email or name (telemetry-safe).</summary>
public record SessionContextResponse(Guid UserId, Guid? TenantId);
