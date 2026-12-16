using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ThreeCommerce.Payments.Domain;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// Keeps a payment account's provider-side webhook endpoint in sync with its lifecycle (pay_disp_4). When an
/// account is activated, the provider endpoint is (re)registered at our <c>/webhooks/{provider}</c> URL and
/// the returned signing secret is rotated into <see cref="WebhookSecretService"/> as one of THAT ACCOUNT's secrets (audit
/// D2, ADR-0092) — additive, so the account's previous secret stays valid during cutover and no in-flight notification is
/// dropped. On suspend the endpoint is disabled, the tracking cleared and the account's secrets deactivated with it (its
/// payments' later events then verify with a platform secret). Both stage their writes: the caller commits them with the
/// account transition and its audit entries in one unit of work. Providers that don't support
/// endpoint management (<see cref="IWebhookRegistrationProvider"/>) are a no-op. All real calls are mode-gated
/// inside the adapter; the mock answers deterministically so the flow is exercised offline / in tests.
/// </summary>
public sealed class WebhookRegistrationService(
    IPaymentProviderRegistry registry,
    WebhookSecretService secrets,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<WebhookRegistrationService> logger)
{
    /// <summary>Registers the account's endpoint and stages its new secret; returns that secret, or null when nothing changed.</summary>
    public async Task<WebhookSecret?> SyncOnActivateAsync(PaymentAccount account, CancellationToken ct)
    {
        // Already registered for this activation cycle — nothing to re-sync until it's suspended.
        if (!string.IsNullOrEmpty(account.WebhookEndpointId))
        {
            return null;
        }

        if (registry.Resolve(account.ToSnapshot()) is not IWebhookRegistrationProvider provider)
        {
            return null; // provider doesn't manage endpoints (e.g. merchant-of-record)
        }

        var url = WebhookUrlFor(account.Provider);
        var registration = await provider.RegisterWebhookAsync(url, ct);

        // Rotate the new secret in (active) for this account; its prior secrets stay active until an operator retires them.
        var secret = secrets.Add(account.Provider, registration.SigningSecret, $"auto: {account.Name} activated", account.Id);
        account.RecordWebhookRegistration(registration.EndpointId, url, time.GetUtcNow());
        logger.LogInformation("Registered webhook endpoint {Endpoint} for account {Account} at {Url}", registration.EndpointId, account.Id, url);
        return secret;
    }

    /// <summary>Disables the account's endpoint and stages the deactivation of its secrets; returns the secrets deactivated.</summary>
    public async Task<IReadOnlyList<WebhookSecret>> DisableOnSuspendAsync(PaymentAccount account, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(account.WebhookEndpointId))
        {
            return [];
        }

        if (registry.Resolve(account.ToSnapshot()) is IWebhookRegistrationProvider provider)
        {
            await provider.DisableWebhookAsync(account.WebhookEndpointId, ct);
        }

        logger.LogInformation("Disabled webhook endpoint {Endpoint} for account {Account}", account.WebhookEndpointId, account.Id);
        account.ClearWebhookRegistration(time.GetUtcNow());

        // The endpoint these secrets signed for sends nothing any more; left active they would also keep a platform secret
        // from verifying this account's payments (ADR-0092), so a later dispute could find no secret allowed to apply it.
        return await secrets.DeactivateForAccountAsync(account.Id, ct);
    }

    private string WebhookUrlFor(string provider)
    {
        // The public base URL of the gateway (which forwards /webhooks/{provider} verbatim to Payments).
        var baseUrl = (configuration["Payments:WebhookBaseUrl"] ?? "http://localhost:8080").TrimEnd('/');
        return $"{baseUrl}/webhooks/{provider.Trim().ToLowerInvariant()}";
    }
}
