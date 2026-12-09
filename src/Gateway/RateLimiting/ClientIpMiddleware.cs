using ThreeCommerce.BuildingBlocks.Observability.ClientIp;

namespace ThreeCommerce.Gateway.RateLimiting;

/// <summary>
/// Settles who the client is before anything keys on it (ADR-0081). Runs right after the trusted-proxy
/// <c>X-Forwarded-For</c> step, so <c>Connection.RemoteIpAddress</c> is already the socket peer or the address a known
/// proxy reported. Then the signed client-IP pair from a server-side caller (storefront server actions, Admin /
/// Supplier Portal sign-in) — when, and only when, its HMAC verifies with this gateway's key and is fresh — replaces
/// it. The pair is ALWAYS stripped, so neither a forged nor a genuine one ever reaches a service.
/// </summary>
public sealed class ClientIpMiddleware(RequestDelegate next, ClientIpSigning signing, TimeProvider clock)
{
    /// <summary><c>HttpContext.Items</c> key: how the client address was settled ("socket" / "forwarded" / "signed").</summary>
    public const string SourceItem = "3c.client-ip.source";

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Request.Headers;
        var ipValue = headers[TrustedClientIp.IpHeader].ToString();
        var signature = headers[TrustedClientIp.SignatureHeader].ToString();
        headers.Remove(TrustedClientIp.IpHeader);
        headers.Remove(TrustedClientIp.SignatureHeader);

        if (signing.Key is { } key
            && TrustedClientIp.TryVerify(ipValue, signature, key, clock.GetUtcNow(), signing.MaxAge, out var ip))
        {
            context.Connection.RemoteIpAddress = ip;
            context.Items[SourceItem] = "signed";
        }
        else
        {
            // ForwardedHeadersMiddleware leaves X-Original-For behind when it applied a known proxy's X-Forwarded-For.
            context.Items[SourceItem] = headers.ContainsKey("X-Original-For") ? "forwarded" : "socket";
        }

        return next(context);
    }
}

/// <summary>The gateway's resolved client-IP verification key (null = signed headers are never trusted).</summary>
public sealed record ClientIpSigning(string? Key, TimeSpan MaxAge);
