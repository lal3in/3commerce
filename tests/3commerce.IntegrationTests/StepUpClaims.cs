namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// The step-up posture a test caller's internal-claims JWT carries (ADR-0085): the <c>mfa</c> posture and the
/// <c>auth_time</c> the gateway mints from the Identity session. The fixtures mint <see cref="Fresh"/> by default — an
/// operator who verified their second factor just now — so a test about something else isn't refused by the step-up
/// gate; step-up tests pass the other postures explicitly.
/// </summary>
public sealed record StepUpClaims(string? Posture, DateTimeOffset? AuthTime)
{
    public static StepUpClaims Fresh => new("enrolled", DateTimeOffset.UtcNow);

    /// <summary>Enrolled, last verified 11 minutes ago — outside the 10-minute window.</summary>
    public static StepUpClaims Stale => new("enrolled", DateTimeOffset.UtcNow.AddMinutes(-11));

    /// <summary>No factor enrolled and the MFA policy doesn't require one: allowed, with a warning.</summary>
    public static StepUpClaims NotEnrolled => new("none", null);

    /// <summary>No factor enrolled but the MFA policy requires one.</summary>
    public static StepUpClaims EnrollmentRequired => new("required", null);

    /// <summary>A token without any posture (an older gateway/Identity): fails closed.</summary>
    public static StepUpClaims Missing => new(null, null);

    public void AddTo(IDictionary<string, object> claims)
    {
        if (Posture is not null)
        {
            claims["mfa"] = Posture;
        }

        if (AuthTime is { } at)
        {
            claims["auth_time"] = at.ToUnixTimeSeconds();
            claims["amr"] = "pwd otp";
        }
    }
}
