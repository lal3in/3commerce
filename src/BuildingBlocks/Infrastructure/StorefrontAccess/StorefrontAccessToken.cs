using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.StorefrontAccess;

/// <summary>What a storefront access token proves (ADR-0083).</summary>
public enum StorefrontAccessKind
{
    /// <summary>The shopper entered the storefront's access password (Password visibility). Bound to the password's version.</summary>
    Password = 1,

    /// <summary>An operator's preview link: opens the store whatever its visibility, also while it is in Preview.</summary>
    Preview = 2,
}

/// <summary>One verified proof: this request may see <see cref="StorefrontId"/> by <see cref="Kind"/>.</summary>
public sealed record StorefrontAccessGrant(Guid StorefrontId, StorefrontAccessKind Kind, string Version, DateTimeOffset ExpiresAt);

/// <summary>
/// The proof that a request may see a non-public storefront (audit B4, ADR-0083). Catalog mints it after checking the
/// store's access password (or for an operator's preview link); the storefront app keeps it in an HttpOnly cookie per
/// store and forwards every one it holds as <see cref="Header"/> on its server-side gateway calls; Catalog and
/// Ordering verify it with the shared key. A browser can't forge one (HMAC-SHA256) and changing the password revokes
/// every password token minted before (the token carries the password's version).
/// <para>Format: <c>sfa1.&lt;storefront id, 32 hex&gt;.&lt;p|v&gt;.&lt;expiry, unix seconds&gt;.&lt;version&gt;.&lt;base64url
/// HMAC-SHA256(key, everything before the last dot)&gt;</c>.</para>
/// </summary>
public static class StorefrontAccessToken
{
    /// <summary>Request header carrying one or more tokens, comma-separated.</summary>
    public const string Header = "X-3C-Storefront-Access";

    /// <summary>Config section: <c>StorefrontAccess:SigningKey</c>.</summary>
    public const string SectionName = "StorefrontAccess";

    /// <summary>
    /// The committed DEV-ONLY key: the default in Development, IGNORED everywhere else (a published key must never
    /// open a store in a real deployment). Catalog and Ordering must share the same key.
    /// </summary>
    public const string DevSigningKey = "dev-only-storefront-access-Qm7f2rT9xLwV4nB8sKc1pZ6yHd3jEa5u";

    /// <summary>Shortest key accepted; a shorter configured key is treated as no key.</summary>
    public const int MinimumKeyLength = 32;

    /// <summary>At most this many tokens are read from one request (a shopper may have unlocked several stores).</summary>
    public const int MaxTokensPerRequest = 8;

    private const string Prefix = "sfa1";
    private const string NoVersion = "-";

    /// <summary>
    /// The key this host signs/verifies with: <c>StorefrontAccess:SigningKey</c> when set; else <see cref="DevSigningKey"/>
    /// in Development; else none (no store is ever opened by a token — fail closed). Outside Development the dev key, or a
    /// key shorter than <see cref="MinimumKeyLength"/>, counts as none.
    /// </summary>
    public static string? ResolveKey(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration[SectionName + ":SigningKey"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            return environment.IsDevelopment() ? DevSigningKey : null;
        }

        if (configured.Length < MinimumKeyLength)
        {
            return null;
        }

        return !environment.IsDevelopment() && string.Equals(configured, DevSigningKey, StringComparison.Ordinal)
            ? null
            : configured;
    }

    /// <summary>Mints a token. <paramref name="version"/> is the password version for <see cref="StorefrontAccessKind.Password"/>.</summary>
    public static string Mint(string key, Guid storefrontId, StorefrontAccessKind kind, DateTimeOffset expiresAt, string? version = null)
    {
        var v = string.IsNullOrEmpty(version) ? NoVersion : version;
        if (v.Contains('.') || v.Contains(','))
        {
            throw new ArgumentException("A token version may not contain '.' or ','.", nameof(version));
        }

        var body = string.Join('.', Prefix, storefrontId.ToString("N"), KindCode(kind),
            expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), v);
        return body + "." + Mac(key, body);
    }

    /// <summary>
    /// The storefront a token names, read WITHOUT verifying it — only for routing (which cookie to store it under).
    /// Never use the result as proof.
    /// </summary>
    public static Guid? PeekStorefrontId(string? token)
    {
        var parts = (token ?? string.Empty).Split('.');
        return parts.Length == 6 && parts[0] == Prefix && Guid.TryParseExact(parts[1], "N", out var id) ? id : null;
    }

    /// <summary>The grant a token proves, or null when it is malformed, forged (constant-time compare) or expired.</summary>
    public static StorefrontAccessGrant? TryVerify(string? token, string? key, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var trimmed = token.Trim();
        var parts = trimmed.Split('.');
        if (parts.Length != 6 || parts[0] != Prefix
            || !Guid.TryParseExact(parts[1], "N", out var storefrontId)
            || ParseKind(parts[2]) is not { } kind
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var expirySeconds))
        {
            return null;
        }

        var body = trimmed[..trimmed.LastIndexOf('.')];
        var expected = Encoding.ASCII.GetBytes(Mac(key, body));
        var actual = Encoding.ASCII.GetBytes(parts[5]);
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            return null;
        }

        DateTimeOffset expiresAt;
        try
        {
            expiresAt = DateTimeOffset.FromUnixTimeSeconds(expirySeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }

        if (expiresAt <= now)
        {
            return null;
        }

        return new StorefrontAccessGrant(storefrontId, kind, parts[4] == NoVersion ? string.Empty : parts[4], expiresAt);
    }

    /// <summary>Every valid grant in the request's <see cref="Header"/> (at most <see cref="MaxTokensPerRequest"/> tokens read).</summary>
    public static IReadOnlyList<StorefrontAccessGrant> ReadGrants(HttpRequest request, string? key, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(key) || !request.Headers.TryGetValue(Header, out var values))
        {
            return [];
        }

        var grants = new List<StorefrontAccessGrant>();
        foreach (var token in values.SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                     .Take(MaxTokensPerRequest))
        {
            if (TryVerify(token, key, now) is { } grant)
            {
                grants.Add(grant);
            }
        }

        return grants;
    }

    /// <summary>
    /// The version a password token is bound to: the first 16 hex chars of SHA-256 over the stored password hash. The hash
    /// is salted afresh on every password change, so a change (or switching away and back) revokes every older token.
    /// Empty when there is no password. Not secret — it reveals nothing about the password.
    /// </summary>
    public static string PasswordVersion(string? passwordHash) =>
        string.IsNullOrEmpty(passwordHash)
            ? string.Empty
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash)))[..16];

    private static string KindCode(StorefrontAccessKind kind) => kind switch
    {
        StorefrontAccessKind.Password => "p",
        StorefrontAccessKind.Preview => "v",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown storefront access kind."),
    };

    private static StorefrontAccessKind? ParseKind(string code) => code switch
    {
        "p" => StorefrontAccessKind.Password,
        "v" => StorefrontAccessKind.Preview,
        _ => null,
    };

    private static string Mac(string key, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(body));
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
