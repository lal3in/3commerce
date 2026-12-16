using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ThreeCommerce.Payments.Domain;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// Webhook signing-secret registry (def_2 / mt6_7). Every active secret of a provider may verify a delivery's signature;
/// which of them may then change a payment is decided against the payment's account (<see cref="WebhookSignature"/>, audit
/// D2, ADR-0092). The legacy config key is a PLATFORM secret, used only while the registry has no active platform secret
/// for the provider, so dev keeps working with zero rows. Rotation: add the new secret, let the provider cut over (both
/// verify), deactivate the old. The writes only stage their change — the caller commits it with its audit entry.
/// </summary>
public sealed class WebhookSecretService(PaymentsDbContext db, IConfiguration configuration, TimeProvider time)
{
    /// <summary>Config fallback per provider — the pre-registry single-secret keys.</summary>
    private static readonly Dictionary<string, string> ConfigFallbacks = new()
    {
        ["stripe"] = "Stripe:WebhookSecret",
    };

    public static string Normalize(string provider) => provider.Trim().ToLowerInvariant();

    /// <summary>The provider's active secrets, newest first, each with its owning account and that account's tenant.</summary>
    public async Task<IReadOnlyList<WebhookSecretCandidate>> GetCandidatesAsync(string provider, CancellationToken ct)
    {
        var normalized = Normalize(provider);
        var candidates = await db.WebhookSecrets.AsNoTracking()
            .Where(s => s.Provider == normalized && s.Active)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => new WebhookSecretCandidate(
                s.Id,
                s.PaymentAccountId,
                db.PaymentAccounts.Where(a => a.Id == s.PaymentAccountId).Select(a => (Guid?)a.TenantId).FirstOrDefault(),
                s.Secret))
            .ToListAsync(ct);

        if (!candidates.Any(c => c.PaymentAccountId is null)
            && ConfigFallbacks.TryGetValue(normalized, out var key)
            && configuration[key] is { Length: > 0 } fallback)
        {
            candidates.Add(new WebhookSecretCandidate(null, null, null, fallback));
        }

        return candidates;
    }

    public async Task<List<WebhookSecret>> ListAsync(string? provider, CancellationToken ct)
    {
        var query = db.WebhookSecrets.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(provider))
        {
            var normalized = Normalize(provider);
            query = query.Where(s => s.Provider == normalized);
        }

        return await query.OrderBy(s => s.Provider).ThenByDescending(s => s.CreatedAt).ToListAsync(ct);
    }

    /// <summary>Stages a new active secret (for <paramref name="paymentAccountId"/>'s endpoint, or the platform's when null).</summary>
    public WebhookSecret Add(string provider, string secret, string? label, Guid? paymentAccountId)
    {
        var entity = new WebhookSecret
        {
            Id = Guid.CreateVersion7(),
            Provider = Normalize(provider),
            Secret = secret,
            Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
            PaymentAccountId = paymentAccountId,
            CreatedAt = time.GetUtcNow(),
        };
        db.WebhookSecrets.Add(entity);
        return entity;
    }

    /// <summary>Stages the deactivation of an active secret; null when there is no such active secret.</summary>
    public async Task<WebhookSecret?> DeactivateAsync(Guid id, CancellationToken ct)
    {
        var entity = await db.WebhookSecrets.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (entity is null || !entity.Active)
        {
            return null;
        }

        entity.Active = false;
        entity.DeactivatedAt = time.GetUtcNow();
        return entity;
    }

    /// <summary>Stages the deactivation of every active secret of <paramref name="paymentAccountId"/> (its endpoint was disabled).</summary>
    public async Task<List<WebhookSecret>> DeactivateForAccountAsync(Guid paymentAccountId, CancellationToken ct)
    {
        var active = await db.WebhookSecrets.Where(s => s.PaymentAccountId == paymentAccountId && s.Active).ToListAsync(ct);
        var now = time.GetUtcNow();
        foreach (var secret in active)
        {
            secret.Active = false;
            secret.DeactivatedAt = now;
        }

        return active;
    }
}
