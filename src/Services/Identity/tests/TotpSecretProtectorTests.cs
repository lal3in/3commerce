using System.Security.Cryptography;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Infrastructure.Security;

namespace ThreeCommerce.Identity.Tests;

/// <summary>
/// TOTP secrets at rest (ADR-0085, audit B6): AES-256-GCM envelopes bound to the user, a key ring for rotation, legacy
/// plaintext rows still readable (until sealed), and no dev key outside Development.
/// </summary>
public class TotpSecretProtectorTests
{
    private static readonly Guid UserA = Guid.Parse("01930000-0000-7000-8000-0000000000a1");
    private static readonly Guid UserB = Guid.Parse("01930000-0000-7000-8000-0000000000b2");

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void A_sealed_secret_round_trips_and_never_contains_the_plaintext()
    {
        var protector = new TotpSecretProtector(NewKey());
        var secret = Totp.GenerateSecret();

        var sealedValue = protector.Protect(secret, UserA);

        Assert.StartsWith(protector.CurrentPrefix, sealedValue);
        Assert.DoesNotContain(secret, sealedValue);
        Assert.Equal(secret, protector.Unprotect(sealedValue, UserA));
        Assert.NotEqual(sealedValue, protector.Protect(secret, UserA)); // fresh nonce every time
        Assert.False(protector.NeedsReseal(sealedValue));
    }

    [Fact]
    public void An_envelope_is_bound_to_its_user_and_to_its_bytes()
    {
        var protector = new TotpSecretProtector(NewKey());
        var sealedValue = protector.Protect(Totp.GenerateSecret(), UserA);

        Assert.Null(protector.Unprotect(sealedValue, UserB)); // copied onto another user's row

        var body = sealedValue[protector.CurrentPrefix.Length..].ToCharArray();
        body[5] = body[5] == 'A' ? 'B' : 'A';
        Assert.Null(protector.Unprotect(protector.CurrentPrefix + new string(body), UserA)); // tampered
        Assert.Null(protector.Unprotect(protector.CurrentPrefix + "not*base64", UserA));
    }

    [Fact]
    public void A_rotated_key_still_opens_old_envelopes_which_then_need_resealing()
    {
        var oldKey = NewKey();
        var secret = Totp.GenerateSecret();
        var oldEnvelope = new TotpSecretProtector(oldKey).Protect(secret, UserA);

        var rotated = new TotpSecretProtector(NewKey(), [oldKey]);
        Assert.Equal(secret, rotated.Unprotect(oldEnvelope, UserA));
        Assert.True(rotated.NeedsReseal(oldEnvelope));

        var unknownKey = new TotpSecretProtector(NewKey());
        Assert.Null(unknownKey.Unprotect(oldEnvelope, UserA)); // a key that isn't in the ring opens nothing
    }

    [Fact]
    public void A_legacy_plaintext_row_reads_as_is_and_needs_sealing()
    {
        var protector = new TotpSecretProtector(NewKey());
        var legacy = Totp.GenerateSecret();

        Assert.False(TotpSecretProtector.IsSealed(legacy));
        Assert.Equal(legacy, protector.Unprotect(legacy, UserA));
        Assert.True(protector.NeedsReseal(legacy));
    }

    [Fact]
    public void Configuration_requires_a_real_key_outside_development()
    {
        Assert.Throws<InvalidOperationException>(() => TotpSecretProtector.FromConfiguration(null, null, isDevelopment: false));
        Assert.Throws<InvalidOperationException>(() => TotpSecretProtector.FromConfiguration(TotpSecretProtector.DevKey, null, isDevelopment: false));
        Assert.Throws<InvalidOperationException>(() => TotpSecretProtector.FromConfiguration("too-short", null, isDevelopment: false));

        // Development falls back to the committed dev key; a configured key is used anywhere.
        Assert.NotNull(TotpSecretProtector.FromConfiguration(null, null, isDevelopment: true));
        var key = NewKey();
        Assert.Equal(
            new TotpSecretProtector(key).CurrentPrefix,
            TotpSecretProtector.FromConfiguration(key, $"{NewKey()}, {NewKey()}", isDevelopment: false).CurrentPrefix);
    }
}
