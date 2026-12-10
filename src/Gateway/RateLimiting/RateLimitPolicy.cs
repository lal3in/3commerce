using System.Threading.RateLimiting;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;
using ThreeCommerce.Gateway.Tenancy;

namespace ThreeCommerce.Gateway.RateLimiting;

/// <summary>How Redis-outage should be handled for the distributed limiter (config toggle, ADR-0044).</summary>
public enum RateLimitOutageMode
{
    /// <summary>Fall back to the in-process limiter — don't lock users out over a cache blip. Default.</summary>
    FailOpen,

    /// <summary>Reject (429) until Redis recovers — stricter abuse protection.</summary>
    FailClosed,
}

/// <summary>Which limiter backend the gateway uses.</summary>
public enum RateLimitBackend
{
    /// <summary>Legacy per-instance in-process limiter (each replica gets its own window).</summary>
    InMemory,

    /// <summary>Shared Redis limiter — one combined window across all replicas.</summary>
    Redis,
}

/// <summary>Bound from the <c>RateLimiting</c> config section.</summary>
public sealed class RateLimitOptions
{
    public RateLimitBackend Backend { get; set; } = RateLimitBackend.InMemory;
    public RateLimitOutageMode OnRedisOutage { get; set; } = RateLimitOutageMode.FailOpen;

    /// <summary>
    /// Per-minute permit limit per CLIENT on the unauthenticated identity mutations (<see cref="RateLimitPolicy.ClassifyAuthRoute"/>)
    /// against credential stuffing. Production default is 30; a single-IP environment (dev/E2E, where the whole test
    /// suite shares one client IP + partition) can raise it via <c>RateLimiting:AuthPermitLimit</c> so the harness
    /// doesn't throttle itself — the enforcement path stays identical.
    /// </summary>
    public int AuthPermitLimit { get; set; } = 30;

    /// <summary>
    /// Per-minute permit limit per ACCOUNT (normalised email, or the session for the MFA steps) on the same routes,
    /// whatever the client address (ADR-0081): many IPs can't brute-force one account. Raised for dev/E2E like
    /// <see cref="AuthPermitLimit"/> (<c>RateLimiting:AccountPermitLimit</c>).
    /// </summary>
    public int AccountPermitLimit { get; set; } = 10;

    /// <summary>Per-minute permit limit for every other (non-auth) endpoint.</summary>
    public int AnyPermitLimit { get; set; } = 1000;
}

/// <summary>Which unauthenticated identity mutation a request is, and what identifies its account.</summary>
public enum AuthRoute
{
    None,
    Login,
    Register,
    ConvertGuest,
    PasswordResetRequest,
    PasswordResetConfirm,
    VerifyEmail,
    MfaChallenge,
    MfaStepUp,

    /// <summary>A storefront's access password (ADR-0083): <c>POST /api/catalog/storefronts/{id}/access</c>.</summary>
    StorefrontUnlock,

    /// <summary>The signed-in user's password change (<c>PUT /api/identity/password</c>) — it re-proves the current password.</summary>
    PasswordChange,
}

/// <summary>
/// The single source of truth for how a request is partitioned and limited — shared by the Redis and the
/// in-process backends so they always agree (ADR-0044, ADR-0081). Every identity mutation an anonymous or
/// half-signed-in caller can make gets a tight per-CLIENT window (tenant + storefront + client IP — the real shopper,
/// see <see cref="ClientIpMiddleware"/>) and, where an account is named, a per-ACCOUNT window on top; everything
/// else is permissive and per client.
/// </summary>
public static class RateLimitPolicy
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public readonly record struct Decision(string Key, string Kind, int PermitLimit, TimeSpan Window);

    /// <summary>
    /// Classifies <c>/api/identity/…</c> — and the storefront password gate <c>/api/catalog/storefronts/{id}/access</c>
    /// (ADR-0083) — by its segments (case-insensitive; empty segments from <c>//</c> ignored, the same way the gateway's
    /// internal-path guard reads them), so a doubled slash or odd casing can't dodge the auth window.
    /// </summary>
    public static AuthRoute ClassifyAuthRoute(string? path)
    {
        var segments = (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        static bool Is(string segment, string name) => segment.Equals(name, StringComparison.OrdinalIgnoreCase);
        if (segments.Length >= 5 && Is(segments[0], "api") && Is(segments[1], "catalog")
            && Is(segments[2], "storefronts") && Is(segments[4], "access"))
        {
            return AuthRoute.StorefrontUnlock;
        }

        if (segments.Length < 3
            || !segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
            || !segments[1].Equals("identity", StringComparison.OrdinalIgnoreCase))
        {
            return AuthRoute.None;
        }

        var first = segments[2];
        var second = segments.Length > 3 ? segments[3] : string.Empty;
        return first switch
        {
            _ when Is(first, "login") => AuthRoute.Login,
            _ when Is(first, "register") => AuthRoute.Register,
            _ when Is(first, "convert-guest") => AuthRoute.ConvertGuest,
            _ when Is(first, "verify-email") => AuthRoute.VerifyEmail,
            _ when Is(first, "password-reset") && Is(second, "confirm") => AuthRoute.PasswordResetConfirm,
            _ when Is(first, "password-reset") => AuthRoute.PasswordResetRequest,
            _ when Is(first, "mfa") && Is(second, "challenge") => AuthRoute.MfaChallenge,
            _ when Is(first, "mfa") && Is(second, "step-up") => AuthRoute.MfaStepUp,
            _ when Is(first, "password") => AuthRoute.PasswordChange,
            _ => AuthRoute.None,
        };
    }

    /// <summary>Where the route's account identifier comes from: the JSON body's email, the session cookie, or nowhere.</summary>
    public static AccountSource AccountSourceFor(AuthRoute route) => route switch
    {
        AuthRoute.Login or AuthRoute.Register or AuthRoute.ConvertGuest or AuthRoute.PasswordResetRequest => AccountSource.Email,
        AuthRoute.MfaChallenge or AuthRoute.MfaStepUp or AuthRoute.PasswordChange => AccountSource.Session,
        _ => AccountSource.None,
    };

    /// <summary>
    /// The windows a request must pass. <paramref name="accountKey"/> is the hashed account identifier
    /// (<see cref="AccountIdentifier"/>), or null when the route names none or it couldn't be read.
    /// </summary>
    public static IReadOnlyList<Decision> Resolve(HttpContext context, RateLimitOptions options, string? accountKey = null)
    {
        var ip = TrustedClientIp.PartitionKey(context.Connection.RemoteIpAddress);
        var tenant = context.Request.Headers.TryGetValue(DomainResolutionMiddleware.TenantHeader, out var tenantHeader)
            ? tenantHeader.ToString()
            : "no-tenant";
        var storefront = context.Request.Headers.TryGetValue(DomainResolutionMiddleware.StorefrontHeader, out var storefrontHeader)
            ? storefrontHeader.ToString()
            : "no-storefront";
        var isAuthPath = ClassifyAuthRoute(context.Request.Path.Value) != AuthRoute.None;

        var kind = isAuthPath ? "auth" : "any";
        var client = new Decision(kind + ":" + tenant + ":" + storefront + ":" + ip, kind,
            isAuthPath ? options.AuthPermitLimit : options.AnyPermitLimit, Window);
        if (!isAuthPath || string.IsNullOrEmpty(accountKey))
        {
            return [client];
        }

        // Email is unique per tenant (ADR-0023), so the account window is tenant-wide, across storefronts and clients.
        return [client, new Decision("acct:" + tenant + ":" + accountKey, "account", options.AccountPermitLimit, Window)];
    }

    /// <summary>
    /// The legacy per-instance limiter (the <c>InMemory</c> backend and the fail-open fallback). The permit
    /// limit is derived from the key's <c>auth:</c> / <c>acct:</c> / <c>any:</c> prefix so it matches <see cref="Resolve"/>.
    /// </summary>
    public static PartitionedRateLimiter<string> CreateInProcessLimiter(RateLimitOptions options) =>
        PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.GetFixedWindowLimiter(
                key,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = PermitLimitForKey(key, options),
                    Window = Window,
                    QueueLimit = 0,
                }));

    public static int PermitLimitForKey(string key, RateLimitOptions options) =>
        key.StartsWith("auth:", StringComparison.Ordinal) ? options.AuthPermitLimit
        : key.StartsWith("acct:", StringComparison.Ordinal) ? options.AccountPermitLimit
        : options.AnyPermitLimit;
}

/// <summary>Where a route's per-account key comes from.</summary>
public enum AccountSource
{
    None,
    Email,
    Session,
}
