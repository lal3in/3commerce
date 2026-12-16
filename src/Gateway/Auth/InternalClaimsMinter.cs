using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ThreeCommerce.Gateway.Auth;

/// <summary>
/// Mints the short-lived ES256 internal-claims JWT (ADR-0012). The gateway is the
/// ONLY holder of the private key; services verify with the public key.
/// </summary>
public sealed class InternalClaimsMinter
{
    public const string Issuer = "3commerce-gateway";
    public const string Audience = "3commerce-internal";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly SigningCredentials _credentials;
    private readonly JsonWebTokenHandler _handler = new();

    public InternalClaimsMinter(IConfiguration configuration, IHostEnvironment environment)
    {
        var pem = configuration["InternalAuth:PrivateKey"]
            ?? throw new InvalidOperationException("InternalAuth:PrivateKey is not configured.");

        // Launch gate (BL-11): never sign with the committed dev key outside Development. The
        // Gateway is deliberately reference-free, so the small fingerprint check lives inline.
        if (!environment.IsDevelopment() && KnownDevKeyFingerprint == Fingerprint(pem))
        {
            throw new InvalidOperationException(
                "Refusing to start with the committed development InternalAuth private key outside " +
                "Development. Rotate per-environment secrets (docs/ops/secrets.md) and supply them " +
                "via the InternalAuth__PrivateKey environment variable.");
        }

        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(pem);
        _credentials = new SigningCredentials(new ECDsaSecurityKey(ecdsa), SecurityAlgorithms.EcdsaSha256);
    }

    public string Mint(Guid userId, string role, Guid sessionId, Guid tenantId, string? email = null,
        string? amr = null, DateTimeOffset? authTime = null, bool emailVerified = false, Guid? supplierEntityId = null,
        string? mfaPosture = null, bool platformAdmin = false)
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["sub"] = userId.ToString(),
            ["role"] = role,
            ["sid"] = sessionId.ToString(),
            ["tenant"] = tenantId.ToString(),
            // Lets services gate verified-only actions (e.g. leaving a product review) without a
            // round-trip to Identity — the freshness is bounded by the 5-minute token lifetime.
            ["email_verified"] = emailVerified ? "true" : "false",
        };
        if (!string.IsNullOrWhiteSpace(email))
        {
            claims["email"] = email;
        }

        // Scopes a supplier-portal login to its own supplier entity — services compare this against the
        // entity being accessed (never trust a client-supplied id).
        if (supplierEntityId is { } supplierId)
        {
            claims["supplier_entity"] = supplierId.ToString();
        }

        // MFA posture (mt6_10): amr "pwd"/"pwd otp"; auth_time = last strong verification, the
        // freshness anchor services compare against StepUp windows.
        if (!string.IsNullOrWhiteSpace(amr))
        {
            claims["amr"] = amr;
        }

        if (authTime is { } strongAuthAt)
        {
            claims["auth_time"] = strongAuthAt.ToUnixTimeSeconds();
        }

        // Step-up posture (ADR-0085): "enrolled" | "none" | "required" — with auth_time, what the services' StepUpGate
        // reads before a sensitive admin action. Omitted (an older Identity) = the gate asks for a step-up.
        if (!string.IsNullOrWhiteSpace(mfaPosture))
        {
            claims["mfa"] = mfaPosture;
        }

        // Platform staff (audit D3, ADR-0093): Identity reports the principal's explicit IsPlatformAdmin flag; services
        // let only a caller carrying it (or the master role) act for another tenant. Omitted for everyone else.
        if (platformAdmin)
        {
            claims["platform_admin"] = "true";
        }

        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = now,
            Expires = now + Lifetime,
            SigningCredentials = _credentials,
            Claims = claims,
        });
    }

    // SHA-256 of the committed dev private key's base64 body (not secret).
    private const string KnownDevKeyFingerprint = "ffe1e85a9de62f89169bb1ff40f687b1c7bc844d36006699ab60b4360d4ad35b";

    private static string Fingerprint(string pem)
    {
        var body = new StringBuilder();
        foreach (var line in pem.Split('\n', '\r'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0 && !trimmed.StartsWith("-----"))
            {
                body.Append(trimmed);
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(body.ToString())));
    }
}
