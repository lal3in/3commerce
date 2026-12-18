using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Providers;
using ThreeCommerce.Payments.Infrastructure.Providers.Mock;

namespace ThreeCommerce.Payments.Api.Endpoints;

public static class WebhookEndpoints
{
    public static IEndpointRouteBuilder MapWebhooks(this IEndpointRouteBuilder app)
    {
        // Anonymous but signature-verified inside the resolved provider adapter (api.md §7, mt6_7).
        // Generalized per-provider route (pay_4): the gateway forwards /webhooks/{provider} verbatim;
        // ResolveByKey picks the adapter, per-provider def_2 secrets verify. /webhooks/stripe still works.
        app.MapPost("/webhooks/{provider}", ProviderWebhook).WithTags("Webhooks").ExcludeFromDescription();

        // Dev/test only: simulate a successful payment for the fake provider.
        app.MapPost("/dev/simulate-payment/{intentId}", SimulatePayment).WithTags("Dev").ExcludeFromDescription();
        // Dev/test only: simulate a chargeback (dispute) opening against a captured payment (phase 2).
        app.MapPost("/dev/simulate-chargeback/{intentId}", SimulateChargeback).WithTags("Dev").ExcludeFromDescription();
        return app;
    }

    private static async Task<Results<Ok, BadRequest, NotFound, ProblemHttpResult, Accepted>> ProviderWebhook(
        string provider, HttpContext http, IPaymentProviderRegistry registry, WebhookSecretService secrets, PaymentEventProcessor processor, CancellationToken ct)
    {
        var key = provider.Trim().ToLowerInvariant();

        // Unknown provider → 404 (the config exception is the "no adapter registered" signal).
        IPaymentProvider adapter;
        try
        {
            adapter = registry.ResolveByKey(key);
        }
        catch (PaymentConfigurationException)
        {
            return TypedResults.NotFound();
        }

        using var reader = new StreamReader(http.Request.Body);
        var payload = await reader.ReadToEndAsync(ct);
        // Signature header name is provider-specific (Stripe-Signature, Paypal-Transmission-Sig, …).
        var signature = http.Request.Headers[WebhookSignatureHeaders.For(key)].ToString();

        // Registry secrets (newest first) with the config fallback (def_2), rotation-safe — each tried ON ITS OWN, so we know
        // which secrets signed the delivery and so whose payments it may change (audit D2, ADR-0092): the processor applies
        // the event only when a secret of the account that settled the payment (or a platform secret, per the rule) signed it.
        var candidates = await secrets.GetCandidatesAsync(key, ct);
        PaymentWebhookEvent? ev = null;
        var signers = new List<WebhookSecretCandidate>();
        foreach (var candidate in candidates)
        {
            if (adapter.ParseWebhook(payload, signature, [candidate.Secret]) is { } parsed)
            {
                ev ??= parsed;
                signers.Add(candidate);
            }
        }

        if (ev is null)
        {
            return TypedResults.BadRequest();
        }

        // The success webhook carries no processing fee for providers that keep it on a balance transaction (Stripe): read it
        // back BEFORE the unit of work so the sale books Dr fees / Cr cash with it, once (audit money F24). A failed read
        // throws → 5xx → the provider redelivers; the event is not recorded, so the sale is never booked fee-less.
        if (ev.Kind == PaymentWebhookKind.PaymentSucceeded && ev.FeeMinor == 0 && adapter is IProcessingFeeProvider feeProvider)
        {
            ev = ev with { FeeMinor = await feeProvider.GetProcessingFeeAsync(ev.PaymentIntentId, ct) };
        }

        return Answer(await processor.ProcessAsync(ev, WebhookSignature.From(signers, candidates), ct), ev);
    }

    /// <summary>
    /// 409 for an event whose payment intent is not known yet (ADR-0075), or that lost a race with another change of its
    /// payment (ADR-0094): it was NOT recorded, and every provider
    /// redelivers a non-2xx (Stripe for up to 3 days), so a later delivery books it once the intent id is written. A 4xx,
    /// not a 503: nothing is wrong with the service, and the 5xx SLO alert must not fire on it. Everything else is 200 —
    /// processed, a duplicate, or accepted unmatched once the retry window ran out.
    /// <para>
    /// 202 for an event signed only by secrets that may not change its payment (ADR-0092): nothing was applied or recorded.
    /// A 2xx, because on a PSP account with several of our endpoints every endpoint receives every event and the delivery
    /// through the owning account's endpoint applies it — a 4xx would only make the provider retry the others for days.
    /// </para>
    /// </summary>
    internal static Results<Ok, BadRequest, NotFound, ProblemHttpResult, Accepted> Answer(WebhookOutcome outcome, PaymentWebhookEvent ev) =>
        outcome switch
        {
            WebhookOutcome.Deferred => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Payment not known yet",
                detail: $"No payment for intent {ev.PaymentIntentId} yet; event {ev.EventId} was not recorded — deliver it again."),
            // Lost a race with another change of the same payment (ADR-0094): nothing applied or recorded. A 4xx like the
            // deferral above — an expected race, not a fault, so it must not trip the 5xx SLO — and the provider redelivers.
            WebhookOutcome.Conflicted => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Concurrent payment update",
                detail: $"Event {ev.EventId} raced another change of the payment for intent {ev.PaymentIntentId} and was not recorded — deliver it again."),
            WebhookOutcome.SignerRefused => TypedResults.Accepted((string?)null),
            _ => TypedResults.Ok(),
        };

    private static async Task<Results<Ok, BadRequest, NotFound, ProblemHttpResult, Accepted>> SimulatePayment(
        string intentId, IHostEnvironment env, PaymentEventProcessor processor, PaymentsDbContext db, long? amountMinor, CancellationToken ct)
    {
        if (!env.IsDevelopment())
        {
            return TypedResults.NotFound();
        }

        // The storefront's dev "complete test payment" button only knows the order, so it sends pi_fake_{order}. A checkout
        // paid with a SAVED card gets pi_fake_{order}_{paymentMethod} from the fake provider (mem_2 made that path
        // testable): resolve the order's own intent so the button completes it too.
        if (!await db.Payments.AnyAsync(p => p.PaymentIntentId == intentId, ct)
            && await db.Payments
                .Where(p => p.PaymentIntentId.StartsWith(intentId + "_"))
                .Select(p => p.PaymentIntentId)
                .FirstOrDefaultAsync(ct) is { } savedCardIntent)
        {
            intentId = savedCardIntent;
        }

        // Use the explicit amount if given, else the pending payment's gross.
        var amount = amountMinor ?? await db.Payments
            .Where(p => p.PaymentIntentId == intentId)
            .Select(p => (long?)p.AmountMinor)
            .FirstOrDefaultAsync(ct) ?? await db.SubscriptionChargeAttempts // a renewal attempt awaiting 3-D Secure
            .Where(a => a.PaymentIntentId == intentId)
            .Select(a => (long?)a.AmountMinor)
            .FirstOrDefaultAsync(ct) ?? await db.UsageChargeAttempts // a usage charge attempt awaiting 3-D Secure (usage_charge_pay_page)
            .Where(a => a.PaymentIntentId == intentId)
            .Select(a => (long?)a.AmountMinor)
            .FirstOrDefaultAsync(ct) ?? 0;

        var ev = new PaymentWebhookEvent(
            EventId: $"evt_sim_{intentId}",
            Kind: PaymentWebhookKind.PaymentSucceeded,
            PaymentIntentId: intentId,
            AmountMinor: amount,
            FeeMinor: FakePaymentProvider.FakeFee(amount),
            FailureReason: null);

        return Answer(await processor.ProcessAsync(ev, ct), ev);
    }

    // Dev-only: simulate a dispute lifecycle event. feeMinor defaults to a flat dispute fee (1500 minor);
    // a distinct EventId per call keeps the inbox idempotency honest across repeated simulations.
    // `outcome` drives which stage: open (default — funds withdrawn), won/reinstated, or lost (chargeback).
    private static async Task<Results<Ok, BadRequest, NotFound, ProblemHttpResult, Accepted>> SimulateChargeback(
        string intentId, IHostEnvironment env, PaymentEventProcessor processor, long? feeMinor, string? outcome, CancellationToken ct)
    {
        if (!env.IsDevelopment())
        {
            return TypedResults.NotFound();
        }

        var kind = (outcome ?? "open").ToLowerInvariant() switch
        {
            "lost" => PaymentWebhookKind.DisputeClosedLost,
            "won" => PaymentWebhookKind.DisputeClosedWon,
            "reinstated" => PaymentWebhookKind.DisputeFundsReinstated,
            _ => PaymentWebhookKind.ChargebackOpened,
        };

        var ev = new PaymentWebhookEvent(
            EventId: $"evt_cb_{intentId}_{DateTime.UtcNow.Ticks}",
            Kind: kind,
            PaymentIntentId: intentId,
            AmountMinor: 0, // the processor reverses the payment's remaining un-refunded gross, not this
            FeeMinor: feeMinor ?? 1500,
            FailureReason: null,
            ProviderDisputeId: $"dp_sim_{intentId}");

        return Answer(await processor.ProcessAsync(ev, ct), ev);
    }
}
