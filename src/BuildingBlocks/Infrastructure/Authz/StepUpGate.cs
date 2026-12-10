using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Authz;

/// <summary>The step-up PEP's verdict for one sensitive admin action (ADR-0085).</summary>
public enum StepUpVerdict
{
    /// <summary>The caller verified their second factor within the freshness window.</summary>
    Fresh = 0,

    /// <summary>No factor enrolled and the MFA policy doesn't require one for this caller: allowed, logged as a warning.</summary>
    Exempt = 1,

    /// <summary>A factor is enrolled but was not verified recently enough (or the posture is unknown) — step up first.</summary>
    Required = 2,

    /// <summary>The MFA policy requires a factor for this caller and none is enrolled — enrol first.</summary>
    EnrollmentRequired = 3,
}

/// <summary>
/// Service-side Policy Enforcement Point for step-up MFA (ADR-0085, audit B6 / D7): a sensitive admin action — refunds,
/// payment accounts, webhook secrets, RBAC changes, operator password resets, payout bank-account approval — needs a
/// second-factor verification within the last <see cref="DefaultMaxAge"/>, on top of the role / permission checks.
/// It reads two claims of the gateway-minted internal-claims JWT (plumbing, no domain rule):
/// <list type="bullet">
/// <item><c>auth_time</c> — unix seconds of the session's last strong verification (login challenge, enrolment
/// confirm, step-up);</item>
/// <item><c>mfa</c> — Identity's posture for the caller: <c>enrolled</c>, <c>none</c> (no factor, policy doesn't
/// require one) or <c>required</c> (no factor, policy requires one). A token without it fails closed.</item>
/// </list>
/// Refusals are <c>403</c> problem+json with <c>errorCode</c> <see cref="RequiredErrorCode"/> (the Admin shows its
/// step-up dialog and retries) or <see cref="EnrollmentRequiredErrorCode"/>; nothing is cached.
/// </summary>
public sealed partial class StepUpGate(TimeProvider time, IConfiguration config, ILogger<StepUpGate> logger)
{
    public const string RequiredErrorCode = "step_up_required";
    public const string EnrollmentRequiredErrorCode = "mfa_enrollment_required";

    /// <summary>Claim carrying the caller's MFA posture (minted by the gateway from Identity introspection).</summary>
    public const string PostureClaim = "mfa";

    /// <summary>Claim carrying the unix time of the session's last strong (second-factor) verification.</summary>
    public const string AuthTimeClaim = "auth_time";

    public const string PostureEnrolled = "enrolled";
    public const string PostureNone = "none";
    public const string PostureRequired = "required";

    /// <summary>Plan default D7: MFA verified within the last 10 minutes. Override with <c>StepUp:MaxAgeSeconds</c>.</summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(10);

    /// <summary>Tolerated clock skew between the gateway/Identity hosts and this one (as the JWT validation's).</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    public TimeSpan MaxAge =>
        config.GetValue<int?>("StepUp:MaxAgeSeconds") is { } seconds && seconds > 0 ? TimeSpan.FromSeconds(seconds) : DefaultMaxAge;

    /// <summary>Evaluates the caller's step-up freshness for one sensitive action.</summary>
    public StepUpVerdict Evaluate(ClaimsPrincipal user) => Evaluate(user, time.GetUtcNow(), MaxAge);

    /// <summary>The rule itself, pure: enrolled + verified within <paramref name="maxAge"/> (± skew) = fresh.</summary>
    public static StepUpVerdict Evaluate(ClaimsPrincipal user, DateTimeOffset now, TimeSpan maxAge)
    {
        switch (user.FindFirstValue(PostureClaim))
        {
            case PostureNone:
                return StepUpVerdict.Exempt;
            case PostureRequired:
                return StepUpVerdict.EnrollmentRequired;
            case PostureEnrolled:
                break;
            default:
                return StepUpVerdict.Required; // unknown / missing posture: fail closed
        }

        if (!long.TryParse(user.FindFirstValue(AuthTimeClaim), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return StepUpVerdict.Required;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(seconds);
        return age >= -ClockSkew && age <= maxAge ? StepUpVerdict.Fresh : StepUpVerdict.Required;
    }

    /// <summary>
    /// Null when <paramref name="user"/> may perform <paramref name="action"/> now; otherwise the 403 problem to return.
    /// An exempt caller (no factor, policy doesn't require one) is allowed with a security-log warning.
    /// </summary>
    public ProblemHttpResult? DenyUnlessFresh(ClaimsPrincipal user, string action)
    {
        var verdict = Evaluate(user);
        var userId = user.FindFirstValue("sub") ?? "none";
        var tenantId = user.FindFirstValue("tenant") ?? "none";
        switch (verdict)
        {
            case StepUpVerdict.Fresh:
                return null;
            case StepUpVerdict.Exempt:
                LogExempt(logger, action, userId, tenantId);
                return null;
            case StepUpVerdict.EnrollmentRequired:
                LogEnrollmentRequired(logger, action, userId, tenantId);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Two-factor authentication required",
                    detail: "This action requires two-factor authentication. Enrol an authenticator under Security, then try again.",
                    extensions: new Dictionary<string, object?> { ["errorCode"] = EnrollmentRequiredErrorCode, ["action"] = action });
            default:
                LogRequired(logger, action, userId, tenantId);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Verification required",
                    detail: $"This action needs a fresh two-factor verification (within the last {(int)MaxAge.TotalMinutes} minutes). Verify your code, then try again.",
                    extensions: new Dictionary<string, object?>
                    {
                        ["errorCode"] = RequiredErrorCode,
                        ["action"] = action,
                        ["maxAgeSeconds"] = (int)MaxAge.TotalSeconds,
                    });
        }
    }

    // Security log (ADR-0065 Q2: BuildingBlocks Authz categories are labelled log_category=security): ids only.
    [LoggerMessage(EventId = 4203, EventName = "StepUpRequired", Level = LogLevel.Warning,
        Message = "Security: step-up required — {Action} refused for user {UserId} in tenant {TenantId} (no fresh second-factor verification)")]
    private static partial void LogRequired(ILogger logger, string action, string userId, string tenantId);

    [LoggerMessage(EventId = 4204, EventName = "StepUpEnrollmentRequired", Level = LogLevel.Warning,
        Message = "Security: step-up impossible — {Action} refused for user {UserId} in tenant {TenantId} (MFA policy requires a factor, none enrolled)")]
    private static partial void LogEnrollmentRequired(ILogger logger, string action, string userId, string tenantId);

    [LoggerMessage(EventId = 4205, EventName = "StepUpExempt", Level = LogLevel.Warning,
        Message = "Security: sensitive action {Action} allowed WITHOUT step-up for user {UserId} in tenant {TenantId} (no factor enrolled; the MFA policy doesn't require one)")]
    private static partial void LogExempt(ILogger logger, string action, string userId, string tenantId);
}

public static class StepUpGateRegistration
{
    /// <summary>Registers the <see cref="StepUpGate"/> (and <see cref="TimeProvider.System"/> unless one is registered).</summary>
    public static IServiceCollection AddStepUpGate(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<StepUpGate>();
        return services;
    }

    /// <summary>
    /// Requires a fresh step-up for this endpoint (ADR-0085): the filter runs before the handler and returns the
    /// gate's 403 problem when the caller hasn't verified their second factor recently. For body-dependent rules
    /// (e.g. an RMA that only refunds when auto-approved) call <see cref="StepUpGate.DenyUnlessFresh"/> in the handler.
    /// </summary>
    public static RouteHandlerBuilder RequireStepUp(this RouteHandlerBuilder builder, string action) =>
        builder
            .AddEndpointFilter(async (context, next) =>
                context.HttpContext.RequestServices.GetRequiredService<StepUpGate>()
                    .DenyUnlessFresh(context.HttpContext.User, action) is { } refused
                    ? refused
                    : await next(context))
            .ProducesProblem(StatusCodes.Status403Forbidden);
}
