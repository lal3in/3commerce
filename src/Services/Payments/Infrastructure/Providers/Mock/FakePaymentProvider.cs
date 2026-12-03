using ThreeCommerce.Payments.Domain;

namespace ThreeCommerce.Payments.Infrastructure.Providers.Mock;

/// <summary>
/// Deterministic mock provider for tests and offline dev without provider keys (ADR-0015: build
/// never blocks on the business). Serves the LocalMock mode as the <c>"mock"</c> provider key.
/// Intent creation is synchronous; "payment happened" is simulated through the dev-only simulate
/// endpoint feeding the SAME <c>PaymentEventProcessor</c>, so the ledger path is identical to Stripe.
/// pay_3 layers <c>MockEmailPaymentProvider</c> (scenario simulation + TEST-only payload capture)
/// over this deterministic core; this class is the seam it extends.
/// </summary>
public sealed class FakePaymentProvider : IPaymentProvider, IDirectDebitProvider, IWebhookRegistrationProvider
{
    public string ProviderKey => "mock";

    public Task<PaymentResponse> AuthorizeAsync(PaymentRequest request, CancellationToken ct)
    {
        var suffix = request.ProviderPaymentMethodId is null
            ? request.OrderId.ToString("N")
            : $"{request.OrderId:N}_{request.ProviderPaymentMethodId}";
        // A subscription renewal attempt or a usage charge (no order) is its own PaymentIntent, as with a real provider
        // (one per idempotency key) — not the order's: a provider event about it must find that charge's attempt /
        // payment, never the order's checkout payment or another usage charge (renewal_usage_refund_path).
        var intentId = request.IdempotencyKey.StartsWith("renew-", StringComparison.Ordinal)
            ? $"pi_fake_renew_{KeyHash(request.IdempotencyKey)}"
            : request.OrderId == Guid.Empty
                ? $"pi_fake_charge_{KeyHash(request.IdempotencyKey)}"
                : $"pi_fake_{suffix}";
        return Task.FromResult(new PaymentResponse(intentId, $"{intentId}_secret_test", PaymentOutcome.Succeeded));
    }

    private static string KeyHash(string idempotencyKey) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(idempotencyKey)))[..24];

    public Task<string> CreateCustomerAsync(Guid userId, string email, CancellationToken ct) =>
        Task.FromResult($"cus_fake_{userId:N}");

    public Task<SetupIntentResult> CreateSetupIntentAsync(string providerCustomerId, CancellationToken ct)
    {
        var id = $"seti_fake_{Guid.CreateVersion7():N}";
        return Task.FromResult(new SetupIntentResult(id, $"{id}_secret_test"));
    }

    public Task<SavedPaymentMethodDetails> GetPaymentMethodAsync(string providerPaymentMethodId, CancellationToken ct)
    {
        var parts = providerPaymentMethodId.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var brand = parts.Length >= 3 ? parts[2] : "visa";
        var last4 = parts.Length >= 4 && parts[3].Length == 4 ? parts[3] : "4242";
        var expiry = parts.Length >= 5 ? parts[4] : "1229";
        var expMonth = int.TryParse(expiry[..Math.Min(2, expiry.Length)], out var month) && month is >= 1 and <= 12 ? month : 12;
        var yearToken = expiry.Length >= 4 ? expiry.Substring(2, 2) : "29";
        var expYear = int.TryParse(yearToken, out var year) ? 2000 + year : DateTimeOffset.UtcNow.Year + 3;
        return Task.FromResult(new SavedPaymentMethodDetails(providerPaymentMethodId, brand, last4, expMonth, expYear));
    }

    public Task<ProviderRefundResult> RefundAsync(string paymentIntentId, long amountMinor, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult(new ProviderRefundResult($"re_fake_{Guid.CreateVersion7():N}", Succeeded: true));

    /// <summary>
    /// A fake intent never settles on its own ("payment happened" is the dev simulate hook), so it is always cancellable.
    /// A simulate fired after the cancel still books — exactly the late-success case the automatic refund covers (ADR-0076).
    /// </summary>
    public Task<ProviderCancelResult> CancelAsync(string paymentIntentId, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult(new ProviderCancelResult(PaymentCancelOutcome.Cancelled));

    public Task<MandateSetupResult> CreateMandateSetupAsync(string providerCustomerId, DirectDebitScheme scheme, string currency, CancellationToken ct)
    {
        var id = $"seti_dd_{scheme.ToString().ToLowerInvariant()}_{Guid.CreateVersion7():N}";
        return Task.FromResult(new MandateSetupResult(id, $"{id}_secret_test"));
    }

    // Deterministic: a fake mandate setup is always "confirmed" so the confirm→activate path is testable
    // without a real client-side acceptance round-trip.
    public Task<MandateConfirmation> GetMandateAsync(string setupIntentId, CancellationToken ct) =>
        Task.FromResult(new MandateConfirmation(true, $"mandate_fake_{setupIntentId}", $"pm_fake_{setupIntentId}"));

    public Task<WebhookRegistrationResult> RegisterWebhookAsync(string url, CancellationToken ct) =>
        Task.FromResult(new WebhookRegistrationResult($"we_fake_{Guid.CreateVersion7():N}", $"whsec_fake_{Guid.CreateVersion7():N}"));

    public Task DisableWebhookAsync(string endpointId, CancellationToken ct) => Task.CompletedTask;

    // Real webhooks come from Stripe; the fake path uses the dev simulate endpoint instead.
    public PaymentWebhookEvent? ParseWebhook(string payload, string signatureHeader, IReadOnlyList<string> secrets) => null;

    /// <summary>Deterministic fake fee (2.9% + 30 minor units) so the ledger fee line is exercised.
    /// A $0 charge incurs no fee — a real PSP takes nothing on a zero-amount payment.</summary>
    public static long FakeFee(long grossMinor) => grossMinor <= 0 ? 0 : (long)Math.Round(grossMinor * 0.029) + 30;
}
