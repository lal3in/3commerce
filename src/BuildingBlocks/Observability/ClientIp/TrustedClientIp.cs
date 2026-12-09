using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ThreeCommerce.BuildingBlocks.Observability.ClientIp;

/// <summary>
/// The shopper's / operator's IP, carried from a server-side caller (the storefront's server actions, the Admin and
/// Supplier Portal sign-in endpoints) to the gateway over a channel a browser can't forge (ADR-0081). The caller sends
/// <see cref="IpHeader"/> plus <see cref="SignatureHeader"/> = <c>&lt;unix seconds&gt;.&lt;base64url HMAC-SHA256(key,
/// "&lt;unix seconds&gt;.&lt;ip&gt;")&gt;</c>; the gateway strips both on every request and, only when the signature
/// verifies with the shared key and is fresh, takes the IP as the client's. A browser-supplied pair without the key
/// is ignored, so the rate limiter keys on the socket peer as before.
/// <para>The storefront has its own TypeScript signer (src/Storefront/lib/client-ip.ts); both are pinned to the same
/// test vector (ClientIpSignatureTests in the gateway tests, client-ip.spec.ts in the storefront).</para>
/// </summary>
public static class TrustedClientIp
{
    public const string IpHeader = "X-3C-Client-Ip";
    public const string SignatureHeader = "X-3C-Client-Ip-Signature";

    /// <summary>Config section: <c>ClientIp:SigningKey</c>, <c>ClientIp:MaxAgeSeconds</c>.</summary>
    public const string SectionName = "ClientIp";

    /// <summary>
    /// The committed DEV-ONLY key (like the InternalAuth dev keypair): the default in Development, and IGNORED
    /// everywhere else — a published key must never make a header trustworthy in a real deployment. The bare-run and
    /// compose scripts hand the same value to the storefront (scripts/lib/client-ip.sh; pinned by a gateway test).
    /// </summary>
    public const string DevSigningKey = "dev-only-client-ip-X-5hzQiWDI48myRC9ibb-pPKpNtJxhh7V7vi9DHjPQE";

    /// <summary>Shortest key accepted; a shorter configured key is treated as no key.</summary>
    public const int MinimumKeyLength = 32;

    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromSeconds(120);

    /// <summary>A signature dated this far in the future still verifies (clock skew between hosts).</summary>
    public static readonly TimeSpan AllowedFutureSkew = TimeSpan.FromSeconds(30);

    /// <summary>Why <see cref="ResolveKey"/> returned no key — logged once at startup.</summary>
    public enum KeyStatus
    {
        Configured,
        DevelopmentDefault,
        Missing,
        TooShort,
        DevKeyOutsideDevelopment,
    }

    /// <summary>
    /// The signing key this host uses: <c>ClientIp:SigningKey</c> when set; else <see cref="DevSigningKey"/> in
    /// Development; else none. Outside Development the dev key (or a key shorter than <see cref="MinimumKeyLength"/>)
    /// counts as none, so a signed header is never trusted on a published secret.
    /// </summary>
    public static (string? Key, KeyStatus Status) ResolveKey(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration[SectionName + ":SigningKey"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            return environment.IsDevelopment() ? (DevSigningKey, KeyStatus.DevelopmentDefault) : (null, KeyStatus.Missing);
        }

        if (configured.Length < MinimumKeyLength)
        {
            return (null, KeyStatus.TooShort);
        }

        if (!environment.IsDevelopment() && string.Equals(configured, DevSigningKey, StringComparison.Ordinal))
        {
            return (null, KeyStatus.DevKeyOutsideDevelopment);
        }

        return (configured, KeyStatus.Configured);
    }

    /// <summary>IPv4-mapped IPv6 (<c>::ffff:1.2.3.4</c>, what Node and dual-stack sockets report) becomes plain IPv4.</summary>
    public static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    /// <summary>
    /// The <see cref="SignatureHeader"/> value for the <see cref="IpHeader"/> text <paramref name="ipHeaderValue"/> at
    /// <paramref name="now"/>: <c>&lt;unix seconds&gt;.&lt;base64url(HMAC-SHA256(key, "&lt;unix seconds&gt;.&lt;ip header text&gt;"))&gt;</c>.
    /// </summary>
    public static string Sign(string ipHeaderValue, string key, DateTimeOffset now)
    {
        var seconds = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return seconds + "." + Mac(key, seconds, ipHeaderValue);
    }

    /// <summary>
    /// True when <paramref name="ipValue"/> parses as an IP and <paramref name="signatureValue"/> is a fresh,
    /// matching signature for it under <paramref name="key"/> (constant-time compare).
    /// </summary>
    public static bool TryVerify(
        string? ipValue, string? signatureValue, string key, DateTimeOffset now, TimeSpan maxAge, out IPAddress? ip)
    {
        ip = null;
        if (string.IsNullOrWhiteSpace(ipValue) || string.IsNullOrWhiteSpace(signatureValue)
            || !IPAddress.TryParse(ipValue.Trim(), out var parsed))
        {
            return false;
        }

        var dot = signatureValue.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || !long.TryParse(signatureValue.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }

        DateTimeOffset signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        if (signedAt < now - maxAge || signedAt > now + AllowedFutureSkew)
        {
            return false;
        }

        // The MAC covers the header text exactly as sent (not a re-formatted address), so signers in other languages
        // needn't reproduce .NET's IPv6 formatting.
        var expected = Encoding.ASCII.GetBytes(Mac(key, signatureValue[..dot], ipValue.Trim()));
        var actual = Encoding.ASCII.GetBytes(signatureValue[(dot + 1)..]);
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            return false;
        }

        ip = Normalize(parsed);
        return true;
    }

    /// <summary>
    /// Adds the signed pair to an outgoing gateway request (Admin / Supplier Portal sign-in). No-op without an IP or a key —
    /// the gateway then keys on this server's own address, as before.
    /// </summary>
    public static void AddTo(HttpRequestMessage request, IPAddress? clientIp, string? key, DateTimeOffset now)
    {
        if (clientIp is null || string.IsNullOrEmpty(key))
        {
            return;
        }

        var ip = Normalize(clientIp).ToString();
        request.Headers.Remove(IpHeader);
        request.Headers.Remove(SignatureHeader);
        request.Headers.TryAddWithoutValidation(IpHeader, ip);
        request.Headers.TryAddWithoutValidation(SignatureHeader, Sign(ip, key, now));
    }

    /// <summary>
    /// The rate-limit partition text for an address: IPv4 as is; IPv6 by its /64 (one subscriber/host typically owns a
    /// whole /64, so per-address keys would hand an attacker 2^64 buckets).
    /// </summary>
    public static string PartitionKey(IPAddress? ip)
    {
        if (ip is null)
        {
            return "unknown";
        }

        var normalized = Normalize(ip);
        if (normalized.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return normalized.ToString();
        }

        var bytes = normalized.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    private static string Mac(string key, string seconds, string ip)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(seconds + "." + ip));
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
