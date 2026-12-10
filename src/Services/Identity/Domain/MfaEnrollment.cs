namespace ThreeCommerce.Identity.Domain;

/// <summary>
/// A user's TOTP factor (mt6_10 enforcement half). The secret must be recoverable to verify codes — unlike passwords or
/// session tokens it can't be hashed — so it is stored ENCRYPTED (ADR-0085, audit B6): <see cref="ProtectedSecret"/> is
/// the AES-GCM envelope Identity's <c>TotpSecretProtector</c> writes with the configured <c>Mfa:SecretKey</c>, bound to
/// <see cref="UserId"/>; a database leak alone yields no second factors. Rows written before that are plaintext Base32
/// until Identity's startup pass (or their next use) encrypts them. Recovery codes ARE hashed (verify-only).
/// </summary>
public class MfaEnrollment
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }

    /// <summary>The encrypted Base32 secret (legacy rows: the plaintext Base32, until re-encrypted).</summary>
    public required string ProtectedSecret { get; set; }

    /// <summary>Set when the user proves possession with a first valid code; only then does login challenge.</summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>SHA-256 hashes of the one-time recovery codes; a used code is removed.</summary>
    public List<string> RecoveryCodeHashes { get; set; } = [];

    /// <summary>
    /// The TOTP time step of the last accepted code (enrolment confirm, login challenge or step-up). A code of this step
    /// or an earlier one is refused — a TOTP code works once (audit B6).
    /// </summary>
    public long? LastUsedTimeStep { get; set; }

    public bool IsConfirmed => ConfirmedAt is not null;
}
