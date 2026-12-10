using System.Security.Cryptography;
using System.Text;

namespace ThreeCommerce.Identity.Infrastructure.Security;

/// <summary>
/// Encrypts TOTP secrets at rest (ADR-0085, audit B6 / security F-E). AES-256-GCM from the BCL (<see cref="AesGcm"/>) —
/// no hand-rolled primitive — under the configured <c>Mfa:SecretKey</c> (32 random bytes, base64 / base64url). Envelope:
/// <c>totp1.&lt;kid&gt;.&lt;base64url(nonce ‖ ciphertext ‖ tag)&gt;</c>, where <c>kid</c> = the first 8 hex chars of
/// SHA-256(key) names the key that sealed it, and the user id is the associated data, so a sealed secret copied onto
/// another user's row doesn't open. <c>Mfa:PreviousSecretKeys</c> (comma-separated) still opens envelopes of a rotated
/// key; <see cref="NeedsReseal"/> tells callers to re-seal those (and legacy plaintext rows) with the current key.
/// In Development without a key, the committed <see cref="DevKey"/> is used; anywhere else a missing key (or the dev
/// key) stops the start — MFA can't work without it.
/// </summary>
public sealed class TotpSecretProtector
{
    public const string Prefix = "totp1.";

    /// <summary>Committed DEV-ONLY key (base64url of 32 bytes). Never accepted outside Development.</summary>
    public const string DevKey = "dev-only-totp-key-0D3vKeyNotForProd-AAAAAAA";

    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] _current;
    private readonly string _currentKid;
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    public TotpSecretProtector(string currentKey, IEnumerable<string>? previousKeys = null)
    {
        _current = Decode(currentKey, "Mfa:SecretKey");
        _currentKid = KeyId(_current);
        _keys[_currentKid] = _current;
        foreach (var previous in previousKeys ?? [])
        {
            if (!string.IsNullOrWhiteSpace(previous))
            {
                var key = Decode(previous.Trim(), "Mfa:PreviousSecretKeys");
                _keys.TryAdd(KeyId(key), key);
            }
        }
    }

    /// <summary>
    /// Builds the protector from configuration: <c>Mfa:SecretKey</c> (+ <c>Mfa:PreviousSecretKeys</c>). Development
    /// falls back to <see cref="DevKey"/>; elsewhere a missing key or the dev key throws.
    /// </summary>
    public static TotpSecretProtector FromConfiguration(string? key, string? previousKeys, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            if (!isDevelopment)
            {
                throw new InvalidOperationException(
                    "Mfa:SecretKey is not configured: TOTP secrets are encrypted at rest with it (ADR-0085). Supply a " +
                    "32-byte base64url key via the Mfa__SecretKey environment variable (scripts/rotate-secrets.sh, docs/ops/secrets.md).");
            }

            key = DevKey;
        }
        else if (!isDevelopment && string.Equals(key.Trim(), DevKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Refusing to start with the committed development Mfa:SecretKey outside Development (ADR-0085). " +
                "Rotate it (scripts/rotate-secrets.sh) and supply it via Mfa__SecretKey.");
        }

        return new TotpSecretProtector(key.Trim(), previousKeys?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>The start of every envelope the current key seals (<c>totp1.&lt;kid&gt;.</c>).</summary>
    public string CurrentPrefix => $"{Prefix}{_currentKid}.";

    /// <summary>Whether a stored value is a sealed envelope (as opposed to a legacy plaintext Base32 secret).</summary>
    public static bool IsSealed(string stored) => stored.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>True for a legacy plaintext row or an envelope sealed with a previous key — re-seal it with the current key.</summary>
    public bool NeedsReseal(string stored) => !stored.StartsWith(CurrentPrefix, StringComparison.Ordinal);

    /// <summary>Seals a Base32 secret for <paramref name="userId"/> with the current key (fresh random nonce).</summary>
    public string Protect(string secretBase32, Guid userId)
    {
        var plaintext = Encoding.ASCII.GetBytes(secretBase32);
        var output = new byte[NonceSize + plaintext.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_current, TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(NonceSize, plaintext.Length), output.AsSpan(NonceSize + plaintext.Length), userId.ToByteArray());
        return $"{Prefix}{_currentKid}.{Base64Url(output)}";
    }

    /// <summary>
    /// The Base32 secret behind a stored value: opens an envelope (current or previous key), or returns a legacy
    /// plaintext row as is. Null when an envelope can't be opened — unknown key, tampered, or bound to another user.
    /// </summary>
    public string? Unprotect(string stored, Guid userId)
    {
        if (!IsSealed(stored))
        {
            return stored;
        }

        var parts = stored[Prefix.Length..].Split('.');
        if (parts.Length != 2 || !_keys.TryGetValue(parts[0], out var key))
        {
            return null;
        }

        byte[] envelope;
        try
        {
            envelope = Convert.FromBase64String(ToBase64(parts[1]));
        }
        catch (FormatException)
        {
            return null;
        }

        if (envelope.Length <= NonceSize + TagSize)
        {
            return null;
        }

        var cipherLength = envelope.Length - NonceSize - TagSize;
        var plaintext = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                envelope.AsSpan(0, NonceSize), envelope.AsSpan(NonceSize, cipherLength),
                envelope.AsSpan(NonceSize + cipherLength), plaintext, userId.ToByteArray());
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        return Encoding.ASCII.GetString(plaintext);
    }

    private static byte[] Decode(string key, string setting)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(ToBase64(key));
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"{setting} must be base64 / base64url of 32 random bytes.");
        }

        return bytes.Length == 32
            ? bytes
            : throw new InvalidOperationException($"{setting} must be 32 bytes (AES-256); it decodes to {bytes.Length}.");
    }

    private static string KeyId(byte[] key) => Convert.ToHexStringLower(SHA256.HashData(key))[..8];

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string ToBase64(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return (s.Length % 4) switch
        {
            2 => s + "==",
            3 => s + "=",
            _ => s,
        };
    }
}
