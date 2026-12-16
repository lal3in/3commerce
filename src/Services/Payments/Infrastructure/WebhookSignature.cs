namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// One webhook signing secret that may verify an inbound delivery: a registry row (or the config fallback, which has no
/// <see cref="SecretId"/>), the payment account it signs for — null for a platform secret — and that account's tenant.
/// </summary>
public sealed record WebhookSecretCandidate(Guid? SecretId, Guid? PaymentAccountId, Guid? AccountTenantId, string Secret);

/// <summary>Who an inbound webhook event is about: the tenant and, when one settled it, the configured payment account.</summary>
public readonly record struct WebhookOwner(Guid TenantId, Guid? PaymentAccountId);

/// <summary>
/// Which secrets verified an inbound webhook delivery, and whether they may change the payment the event is about
/// (audit D2, ADR-0092). The signature alone proves only that SOME active secret signed it; this binds it to the owner:
/// <list type="bullet">
/// <item>a payment settled through account A: one of A's secrets — a platform secret only while A has no active secret of
/// its own for the provider (an account whose endpoint was never registered, or was disabled);</item>
/// <item>a payment settled through the platform's own default account (renewals, usage charges, a storefront without a
/// configured account) or recorded before payments carried their account: a platform secret, or a secret of an account of
/// the payment's tenant;</item>
/// <item>an internal source (the Development-only simulate hooks, consumers) is trusted.</item>
/// </list>
/// An event whose owner is not known yet is only parked for a redelivery (ADR-0075) and books nothing, so any verifying
/// secret may defer it; the redelivery is checked against the owner then known.
/// </summary>
public sealed class WebhookSignature
{
    private readonly IReadOnlyList<WebhookSecretCandidate> _signers;
    private readonly IReadOnlySet<Guid> _accountsWithSecrets;

    private WebhookSignature(IReadOnlyList<WebhookSecretCandidate> signers, IReadOnlySet<Guid> accountsWithSecrets, bool isInternal)
    {
        _signers = signers;
        _accountsWithSecrets = accountsWithSecrets;
        IsInternal = isInternal;
    }

    /// <summary>An event raised inside the platform (the dev simulate hooks, tests): no signature to bind.</summary>
    public static WebhookSignature Internal { get; } = new([], new HashSet<Guid>(), isInternal: true);

    /// <param name="signers">Every candidate secret that verified the delivery (Stripe signs with several during a roll).</param>
    /// <param name="candidates">Every active candidate for the provider — tells which accounts have secrets of their own.</param>
    public static WebhookSignature From(IReadOnlyList<WebhookSecretCandidate> signers, IEnumerable<WebhookSecretCandidate> candidates) =>
        new(signers, candidates.Where(c => c.PaymentAccountId is not null).Select(c => c.PaymentAccountId!.Value).ToHashSet(), isInternal: false);

    public bool IsInternal { get; }

    /// <summary>For logs: which secrets verified the delivery (ids only, never the secret).</summary>
    public string Describe() => IsInternal
        ? "internal"
        : string.Join(",", _signers.Select(s => $"{s.SecretId?.ToString() ?? "config"}@{s.PaymentAccountId?.ToString() ?? "platform"}"));

    /// <summary>Whether this signature may change <paramref name="owner"/>'s payment (see the type summary).</summary>
    public bool Admits(WebhookOwner owner)
    {
        if (IsInternal)
        {
            return true;
        }

        if (owner.PaymentAccountId is { } account)
        {
            return _signers.Any(s => s.PaymentAccountId == account)
                   || (!_accountsWithSecrets.Contains(account) && _signers.Any(s => s.PaymentAccountId is null));
        }

        return _signers.Any(s => s.PaymentAccountId is null || s.AccountTenantId == owner.TenantId);
    }
}
