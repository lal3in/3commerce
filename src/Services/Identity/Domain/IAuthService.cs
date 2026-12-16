namespace ThreeCommerce.Identity.Domain;

/// <summary>
/// The replaceability seam required by ADR-0012: if a security audit fails the
/// custom implementation, this interface is reimplemented over ASP.NET Identity
/// or an external IdP without touching callers.
/// All failure results are deliberately generic — no user enumeration.
/// </summary>
public interface IAuthService
{
    /// <summary>Always behaves identically whether or not the email already exists.</summary>
    public Task<RegisterResult> RegisterAsync(string email, string password, MemberProfile? profile, CancellationToken ct);

    public Task<LoginResult?> LoginAsync(string email, string password, CancellationToken ct);

    public Task LogoutAsync(string rawSessionToken, CancellationToken ct);

    public Task<bool> VerifyEmailAsync(string rawToken, CancellationToken ct);

    /// <summary>Always succeeds from the caller's perspective (no enumeration).</summary>
    public Task RequestPasswordResetAsync(string email, CancellationToken ct);

    /// <summary>On success revokes ALL of the user's sessions.</summary>
    public Task<bool> ConfirmPasswordResetAsync(string rawToken, string newPassword, CancellationToken ct);

    /// <summary>Gateway-only: resolves an opaque session token to claims. MFA-pending sessions resolve to null.</summary>
    public Task<SessionInfo?> IntrospectAsync(string rawSessionToken, CancellationToken ct);

    // MFA (mt6_10 enforcement half). All token-keyed like Logout — a pending session holds no claims,
    // so these are the only operations it can perform.

    /// <summary>Null when the token resolves to no live session (pending counts as live here).</summary>
    public Task<MfaStatus?> GetMfaStatusAsync(string rawSessionToken, CancellationToken ct);

    /// <summary>Starts (or restarts an unconfirmed) enrollment. Null: no fully-authenticated session, or already confirmed.</summary>
    public Task<MfaEnrollmentStart?> BeginMfaEnrollmentAsync(string rawSessionToken, CancellationToken ct);

    /// <summary>Proves authenticator possession; returns the one-time recovery codes exactly once. Null on failure.</summary>
    public Task<IReadOnlyList<string>?> ConfirmMfaEnrollmentAsync(string rawSessionToken, string code, CancellationToken ct);

    /// <summary>Completes an MFA-pending login with a TOTP code or a recovery code (which is consumed).</summary>
    public Task<bool> CompleteMfaChallengeAsync(string rawSessionToken, string code, CancellationToken ct);

    /// <summary>Re-verifies the factor on an active session, refreshing the StepUp freshness anchor.</summary>
    public Task<bool> StepUpAsync(string rawSessionToken, string code, CancellationToken ct);

    /// <summary>
    /// The signed-in user replaces their password (re-proving the current one), clears an operator reset's
    /// must-change flag and ends every OTHER session. Admits the claim-less session of a must-change user, never an
    /// MFA-pending one.
    /// </summary>
    public Task<PasswordChangeResult> ChangePasswordAsync(string rawSessionToken, string currentPassword, string newPassword, CancellationToken ct);
}

public enum PasswordChangeResult
{
    Changed = 1,
    NoSession = 2,
    WrongPassword = 3,
    SamePassword = 4,
}

/// <summary>Structured member profile captured at registration (mem_1). First/Last are the required legal name.</summary>
public sealed record MemberProfile(
    string? Title, string? FirstName, string? MiddleName, string? LastName, string? PreferredName,
    string? Phone, DateOnly? DateOfBirth, bool MarketingConsent);

public sealed record RegisterResult(bool IsNewUser);

/// <summary><paramref name="PasswordChangeRequired"/>: an operator reset the password — the session holds no claims until it is changed.</summary>
public sealed record LoginResult(
    string RawSessionToken, Guid UserId, string Role, DateTimeOffset ExpiresAt, bool MfaPending = false, bool PasswordChangeRequired = false);

/// <summary>
/// <paramref name="MfaPosture"/> (ADR-0085, appended): <c>enrolled</c> | <c>none</c> (no factor, the MFA policy doesn't
/// require one) | <c>required</c> (no factor, the policy requires one) — minted as the <c>mfa</c> claim the services'
/// step-up gate reads beside <c>auth_time</c> (= <paramref name="StrongAuthAt"/>). Null only from an older Identity, which
/// the gate treats as "step up first".
/// <paramref name="IsPlatformAdmin"/> (audit D3, ADR-0093, appended): the session's principal is explicitly platform staff
/// (<c>Principal.IsPlatformAdmin</c>) — minted as the <c>platform_admin</c> claim that lets it act for another tenant.
/// Never derived from the <c>admin</c> role.
/// </summary>
public sealed record SessionInfo(
    Guid SessionId, Guid UserId, Guid TenantId, string Role, string Email, DateTimeOffset ExpiresAt,
    DateTimeOffset? StrongAuthAt = null, string Amr = "pwd", bool EmailVerified = false, Guid? SupplierEntityId = null,
    string? MfaPosture = null, bool IsPlatformAdmin = false);

/// <summary>The <see cref="SessionInfo.MfaPosture"/> values (the services' step-up gate compares the same strings).</summary>
public static class MfaPostures
{
    public const string Enrolled = "enrolled";
    public const string None = "none";
    public const string Required = "required";

    public static string Of(bool enrolled, bool policyRequires) => enrolled ? Enrolled : policyRequires ? Required : None;
}

/// <summary><paramref name="Required"/>: the effective MfaPolicy demands a factor for this user (nag/enroll signal).</summary>
public sealed record MfaStatus(bool Enrolled, bool Pending, bool Required);

public sealed record MfaEnrollmentStart(string SecretBase32, string OtpauthUri);
