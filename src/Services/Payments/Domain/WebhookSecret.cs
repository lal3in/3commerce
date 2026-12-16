namespace ThreeCommerce.Payments.Domain;

/// <summary>
/// A provider webhook signing secret (mt6_7 registry half, def_2). The secret must be recoverable to verify HMAC
/// signatures, so it is stored as pasted from the provider dashboard (or as the provider returned it when an account's
/// endpoint was registered); admin surfaces only ever see <see cref="Masked"/>. Rotation = add the new secret, keep the old
/// one active until the provider cut-over, then deactivate it — every active secret of the same owner verifies.
/// <para>
/// Owned by a <see cref="PaymentAccount"/> (and so a tenant) or by the platform (audit D2, ADR-0092): an event about a
/// payment is applied only when a secret of the account that settled it signed it (a platform secret only while that account
/// has none of its own) — a secret of another tenant's account verifies the signature but changes nothing.
/// </para>
/// </summary>
public class WebhookSecret
{
    public Guid Id { get; init; }

    /// <summary>Lowercase provider key matching the /webhooks/{provider} route (e.g. "stripe").</summary>
    public required string Provider { get; init; }

    public required string Secret { get; init; }

    /// <summary>
    /// The payment account whose provider endpoint this secret signs for; null = a platform secret (the platform's own
    /// endpoint: renewals, usage charges, and payments settled through the host default account).
    /// </summary>
    public Guid? PaymentAccountId { get; init; }

    /// <summary>Operator note, e.g. "live key rotated 2026-07".</summary>
    public string? Label { get; set; }

    public bool Active { get; set; } = true;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DeactivatedAt { get; set; }

    /// <summary>The only representation that leaves the service: first 4 + last 4 characters.</summary>
    public string Masked => Secret.Length <= 8 ? "********" : $"{Secret[..4]}…{Secret[^4..]}";
}
