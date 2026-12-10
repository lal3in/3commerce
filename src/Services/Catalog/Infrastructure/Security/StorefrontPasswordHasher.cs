using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace ThreeCommerce.Catalog.Infrastructure.Security;

/// <summary>
/// Argon2id for storefront ACCESS passwords (ADR-0083) — Konscious, the vetted library Identity uses for account
/// passwords (ADR-0012 forbids hand-rolled crypto). Same OWASP first-choice parameters and the same self-describing
/// encoding as Identity's <c>Argon2idPasswordHasher</c> (m=19456 KiB, t=2, p=1); duplicated rather than shared, because
/// services share plumbing, not domain code, and the two kinds of password may diverge.
/// </summary>
public sealed class StorefrontPasswordHasher
{
    private const int MemoryKib = 19_456;
    private const int Iterations = 2;
    private const int Parallelism = 1;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    // Upper bounds on a stored hash's parameters, so a corrupt row can't make one verification allocate gigabytes.
    private const int MaxMemoryKib = 262_144;
    private const int MaxIterations = 10;
    private const int MaxParallelism = 8;

    public string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Compute(password, salt, MemoryKib, Iterations, Parallelism);
        return $"argon2id$m={MemoryKib},t={Iterations},p={Parallelism}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>True when <paramref name="password"/> matches <paramref name="encodedHash"/>; false for any malformed hash.</summary>
    public bool Verify(string password, string? encodedHash)
    {
        var parts = (encodedHash ?? string.Empty).Split('$');
        if (parts.Length != 4 || parts[0] != "argon2id")
        {
            return false;
        }

        try
        {
            var parameters = parts[1].Split(',')
                .Select(p => p.Split('='))
                .ToDictionary(kv => kv[0], kv => int.Parse(kv[1], CultureInfo.InvariantCulture));
            var m = parameters["m"];
            var t = parameters["t"];
            var p = parameters["p"];
            if (m is < 8 or > MaxMemoryKib || t is < 1 or > MaxIterations || p is < 1 or > MaxParallelism)
            {
                return false;
            }

            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Compute(password, salt, m, t, p);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException or IndexOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    private static byte[] Compute(string password, byte[] salt, int memoryKib, int iterations, int parallelism)
    {
        using var argon2 = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memoryKib,
            Iterations = iterations,
            DegreeOfParallelism = parallelism,
        };
        return argon2.GetBytes(HashBytes);
    }
}
