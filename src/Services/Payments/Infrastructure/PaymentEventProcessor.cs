using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Redis;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>What became of one webhook delivery — the endpoint answers 409 only for <see cref="Deferred"/> (ADR-0075).</summary>
public enum WebhookOutcome
{
    /// <summary>Processed now (or recorded with nothing to do): answer 2xx.</summary>
    Processed = 1,

    /// <summary>Already processed earlier (same provider event id): answer 2xx.</summary>
    Duplicate = 2,

    /// <summary>The event's payment intent is not known yet; NOT recorded — answer non-2xx so the provider redelivers it.</summary>
    Deferred = 3,

    /// <summary>The intent stayed unknown for the whole retry window; recorded unmatched and alerted on — answer 2xx.</summary>
    AcceptedUnmatched = 4,

    /// <summary>
    /// Signed only by secrets that may not change this payment — another account's (ADR-0092): nothing applied, nothing
    /// recorded, security-logged — answer 2xx (the owning account's own delivery applies it).
    /// </summary>
    SignerRefused = 5,

    /// <summary>
    /// Lost a race with another change of the same payment (ADR-0094) — a concurrent dispute event that booked the same
    /// reversal, a refund or status change that committed meanwhile: nothing applied, NOT recorded — answer non-2xx so
    /// the provider redelivers it; the redelivery applies it on the winner's state (a reversal already booked is not
    /// booked again).
    /// </summary>
    Conflicted = 6,
}

/// <summary>
/// The single place a payment outcome becomes ledger truth. Both the real Stripe webhook
/// endpoint and the dev simulate endpoint feed here. Idempotent by provider event id, so
/// redelivered/duplicated webhooks post exactly one journal entry (NFR-3).
///
/// A Redis dedupe fast-path (ADR-0044) drops already-processed duplicate deliveries before they touch
/// Postgres. It is a positive cache populated only after the WebhookInbox row commits, so the Postgres
/// WebhookInbox remains the exactly-once guarantee — a Redis outage or evicted key just falls through to it.
///
/// An event for an intent that is not known yet — it overtook the write of the intent id at checkout (ADR-0075) —
/// is never recorded as processed: it is parked in <see cref="PaymentsDbContext.UnmatchedWebhookEvents"/> and answered
/// <see cref="WebhookOutcome.Deferred"/>, so the provider redelivers it and a later delivery books it. Only after
/// <c>Payments:Webhooks:UnmatchedRetryWindowHours</c> (default 24) since its first delivery is it accepted unmatched
/// (recorded, error-logged, <c>payments_webhook_unmatched_total{outcome="accepted"}</c>), so an event that was never ours
/// (another integration on the same provider account) cannot be redelivered forever.
/// <para>
/// A success for a payment whose ORDER WAS CANCELLED — voided by <c>PaymentsOrderCancelledConsumer</c>, or an order Payments
/// recorded as cancelled — is an orphan (ADR-0076): it is booked like any sale and then refunded in full in the same unit
/// of work (<see cref="CancelledOrderPayments"/>), and no <see cref="PaymentSucceeded"/> is published, so the cancelled order
/// stays cancelled. Failure / void events for a cancelled order publish nothing either: its saga has already finished.
/// </para>
/// </summary>
public sealed partial class PaymentEventProcessor(
    PaymentsDbContext db,
    IPublishEndpoint publisher,
    IDedupeStore dedupe,
    TimeProvider time,
    ILogger<PaymentEventProcessor> logger,
    SubscriptionService subscriptions,
    Consumers.UsageChargeBilling usageCharges,
    CancelledOrderPayments cancelledOrders,
    IConfiguration? configuration = null,
    Domain.IPaymentProviderRegistry? providers = null)
{
    // Covers the providers' redelivery window; Postgres backstops anything older, so this only bounds
    // how long the fast-path drops duplicates without a Postgres read.
    private static readonly TimeSpan DedupeTtl = TimeSpan.FromDays(3);

    /// <summary>Unmatched events purged per delivery at most (the ones the provider stopped redelivering).</summary>
    private const int PurgeBatch = 100;

    /// <summary>
    /// How long after its first delivery an event for an unknown intent is still answered "retry" (ADR-0075). Stripe
    /// redelivers for up to 3 days and PayPal similarly; a real intent id is written within seconds of the provider call,
    /// so 24 h leaves ample room for a stalled authorization to be redriven. 0 = accept at once (the pre-ADR-0075 behaviour).
    /// </summary>
    private TimeSpan UnmatchedRetryWindow { get; } = TimeSpan.FromHours(
        configuration?.GetValue<double?>("Payments:Webhooks:UnmatchedRetryWindowHours") is { } hours and >= 0 ? hours : 24);

    /// <summary>Processes an event raised inside the platform (the Development-only simulate hooks): no signature to bind.</summary>
    public Task<WebhookOutcome> ProcessAsync(PaymentWebhookEvent ev, CancellationToken ct) =>
        ProcessAsync(ev, WebhookSignature.Internal, ct);

    /// <summary>
    /// Processes an inbound provider event that <paramref name="signature"/> verified. It changes a payment (or a renewal /
    /// usage charge attempt) only when the signature may change THAT payment (<see cref="WebhookSignature.Admits"/>, audit D2,
    /// ADR-0092) — checked once the payment is resolved and before anything is written; refused, nothing is recorded.
    /// </summary>
    /// <para>
    /// Two deliveries that change the same payment at once (Stripe sends <c>charge.dispute.created</c> and
    /// <c>charge.dispute.funds_withdrawn</c> together; a refund may commit meanwhile) cannot both apply: the payment's
    /// status and refunded amount are concurrency tokens and a dispute reversal / reinstatement reference is unique
    /// (ADR-0076, ADR-0094). The loser's whole unit of work rolls back and it is answered <see cref="WebhookOutcome.Conflicted"/>.
    /// </para>
    public async Task<WebhookOutcome> ProcessAsync(PaymentWebhookEvent ev, WebhookSignature signature, CancellationToken ct)
    {
        try
        {
            return await ApplyAsync(ev, signature, ct);
        }
        catch (DbUpdateException e) when (IsLostRace(e))
        {
            db.ChangeTracker.Clear(); // the inbox row, the reversal, the staged outbox messages: none of it was committed
            logger.LogWarning(
                "Webhook {EventId} ({Kind}) for intent {Intent} lost a race with another change of its payment ({Conflict}); not recorded — the provider redelivers it",
                ev.EventId, ev.Kind, ev.PaymentIntentId, e is DbUpdateConcurrencyException ? "concurrency token" : PaymentsDbContext.DisputeReferenceIndex);
            PaymentWebhookMetrics.RecordConflict(ev.Kind.ToString());
            return WebhookOutcome.Conflicted;
        }
    }

    /// <summary>
    /// A save that lost to a concurrent writer of the same payment: the status / refunded amount it was read with changed
    /// (<see cref="DbUpdateConcurrencyException"/>), or the dispute reversal / reinstatement it books was booked by the
    /// other delivery first (23505 on <see cref="PaymentsDbContext.DisputeReferenceIndex"/>).
    /// </summary>
    internal static bool IsLostRace(DbUpdateException e) =>
        e is DbUpdateConcurrencyException
        || e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: PaymentsDbContext.DisputeReferenceIndex };

    private async Task<PaymentWebhookEvent> WithProcessingFeeAsync(PaymentWebhookEvent ev, Payment payment, CancellationToken ct)
    {
        if (ev.FeeMinor != 0 || providers is null || payment.Kind != PaymentKind.Order)
        {
            return ev;
        }

        IPaymentProvider adapter;
        try
        {
            adapter = providers.ResolveByKey(payment.Provider);
        }
        catch (PaymentConfigurationException)
        {
            return ev;
        }

        if (adapter is not IProcessingFeeProvider feeProvider)
        {
            return ev;
        }

        try
        {
            return ev with { FeeMinor = await feeProvider.GetProcessingFeeAsync(ev.PaymentIntentId, ct) };
        }
        catch (PaymentConfigurationException)
        {
            logger.LogWarning("Provider {Provider} is not configured: sale for {Intent} booked without a processing fee", payment.Provider, ev.PaymentIntentId);
            return ev;
        }
    }

    private async Task<WebhookOutcome> ApplyAsync(PaymentWebhookEvent ev, WebhookSignature signature, CancellationToken ct)
    {
        var dedupeKey = "webhook:" + ev.EventId;

        // Fast-path: a confirmed, already-processed duplicate never touches Postgres.
        if (await dedupe.IsProcessedAsync(dedupeKey, ct))
        {
            RedisMetrics.RecordIdempotencyDedupe("hit");
            logger.LogInformation("Webhook {EventId} already processed (Redis fast-path); skipping", ev.EventId);
            return WebhookOutcome.Duplicate;
        }

        RedisMetrics.RecordIdempotencyDedupe("miss");

        // Durable guard (source of truth): the WebhookInbox still dedupes exactly-once even when Redis is
        // cold/unavailable or a key was evicted.
        if (await db.WebhookInbox.AnyAsync(x => x.EventId == ev.EventId, ct))
        {
            logger.LogInformation("Webhook {EventId} already processed; skipping", ev.EventId);
            await dedupe.MarkProcessedAsync(dedupeKey, DedupeTtl, ct); // re-prime the fast-path
            return WebhookOutcome.Duplicate;
        }

        var inbox = new WebhookInboxEntry { EventId = ev.EventId, ReceivedAt = time.GetUtcNow() };
        db.WebhookInbox.Add(inbox);

        // A redelivery of an event that was deferred earlier: it is processed now, so its parked row goes with it.
        var parked = await db.UnmatchedWebhookEvents.SingleOrDefaultAsync(u => u.EventId == ev.EventId, ct);

        var payment = ev.PaymentIntentId is { Length: > 0 }
            ? await db.Payments.SingleOrDefaultAsync(p => p.PaymentIntentId == ev.PaymentIntentId, ct)
            : null;
        if (payment is null && ev.OrderId is { } orderId && ev.PaymentIntentId is { Length: > 0 })
        {
            // The event overtook the write of the intent id: checkout's Payment row is committed (Pending) BEFORE the
            // provider is called, the intent id only after it answers (ADR-0075). The provider echoed the order back, so
            // attach the intent to that order's payment — only one still waiting for its intent id, never another one.
            payment = await db.Payments.SingleOrDefaultAsync(
                p => p.OrderId == orderId && p.Kind == PaymentKind.Order && p.PaymentIntentId == string.Empty, ct);
            if (payment is not null)
            {
                payment.PaymentIntentId = ev.PaymentIntentId;
                logger.LogInformation(
                    "Webhook {EventId} attached intent {Intent} to order {OrderId}'s payment ahead of the authorization", ev.EventId, ev.PaymentIntentId, orderId);
            }
        }

        if (payment is not null && !signature.Admits(new WebhookOwner(payment.TenantId, payment.PaymentAccountId)))
        {
            return Refuse(ev, signature, payment.TenantId, payment.PaymentAccountId);
        }

        // A renewal / usage charge attempt settles through the platform's own default account (no Payment row yet).
        if (payment is null && await ChargeAttemptTenantAsync(ev.PaymentIntentId, ct) is { } attemptTenant
            && !signature.Admits(new WebhookOwner(attemptTenant, null)))
        {
            return Refuse(ev, signature, attemptTenant, null);
        }

        if (payment is null
            && ev.Kind == PaymentWebhookKind.PaymentSucceeded
            && (await subscriptions.SettleAttemptAsync(ev.PaymentIntentId, ct)
                || await usageCharges.SettleAttemptAsync(ev.PaymentIntentId, ct)))
        {
            // A subscription renewal attempt (no Payment row) settled later — the customer finished 3-D Secure on
            // the pay page (ADR-0057 amendment 2026-10-27) — or a usage charge attempt did (usage_charge_failure_feedback).
            // Settled with the inbox row, exactly once; its settled event (ADR-0063 P4b) commits with it.
            await CommitAsync(dedupeKey, parked, ct);
            return WebhookOutcome.Processed;
        }

        if (payment is null && await IsChargeAttemptAsync(ev.PaymentIntentId, ct))
        {
            // A renewal / usage charge attempt's other events (failed, voided …) carry nothing to book: the attempt's own
            // answer already did. Known to us, so recorded — never parked for a redelivery.
            logger.LogInformation("Webhook {EventId} ({Kind}) for charge attempt intent {Intent}: nothing to do", ev.EventId, ev.Kind, ev.PaymentIntentId);
            await CommitAsync(dedupeKey, parked, ct);
            return WebhookOutcome.Processed;
        }

        if (payment is null)
        {
            return await DeferOrAcceptAsync(ev, inbox, parked, dedupeKey, ct);
        }

        // A renewal / usage charge's payment exists only once the charge SETTLED and was booked (renewal_usage_refund_path),
        // so its own payment-lifecycle events (succeeded / failed / voided — a redelivery, or the success webhook every
        // off-session charge also sends) carry nothing new: never an order sale, never an order PaymentSucceeded. Its
        // refund and dispute events below are handled like an order payment's, under the charge's own references.
        if (payment.Kind != PaymentKind.Order
            && ev.Kind is PaymentWebhookKind.PaymentSucceeded or PaymentWebhookKind.PaymentFailed or PaymentWebhookKind.PaymentVoided)
        {
            logger.LogInformation(
                "Webhook {EventId} ({Kind}) for charge {ChargeReference}: already settled and booked; nothing to do",
                ev.EventId, ev.Kind, payment.ChargeReference);
            await CommitAsync(dedupeKey, parked, ct);
            return WebhookOutcome.Processed;
        }

        string? outcome = null; // payments_payment_outcome_total, recorded once the change is committed (ADR-0089)
        switch (ev.Kind)
        {
            // Only an open payment can succeed: Pending, Failed (a shopper may retry a declined card on the same intent) or
            // Voided (its order was cancelled, ADR-0076). A success for a payment already captured, refunded or disputed
            // is a stale duplicate under another event id — booking it again would double the sale.
            case PaymentWebhookKind.PaymentSucceeded when payment.Status is PaymentStatus.Pending or PaymentStatus.Failed or PaymentStatus.Voided:
                // Only now — the signer is admitted and the success will really be applied — read the processing fee a provider
                // keeps off its success webhook (Stripe: the balance transaction, audit money F24). A failed read throws → 5xx →
                // the provider redelivers; the sale is never booked fee-less. An unconfigured provider (keyless dev/test) has none.
                ev = await WithProcessingFeeAsync(ev, payment, ct);
                var orphan = payment.Status == PaymentStatus.Voided || await cancelledOrders.IsCancelledAsync(payment.OrderId, ct);
                payment.Status = PaymentStatus.Succeeded;
                outcome = "succeeded";
                // Route revenue/tax to the storefront's own accounts when we know the storefront and
                // have its projected codes (phase 2); otherwise the shared revenue.sales / tax accounts.
                var accounts = payment.StorefrontId is { } sid
                    ? await db.StorefrontLedgerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.StorefrontId == sid, ct)
                    : null;
                var sale = Ledger.Sale(
                    payment.OrderId, payment.AmountMinor, payment.TaxMinor, ev.FeeMinor, payment.Currency, time.GetUtcNow(),
                    payment.MethodKind, payment.Provider, accounts?.RevenueAccountCode, accounts?.TaxAccountCode, accounts?.ReceivableAccountCode,
                    payment.ShippingMinor, accounts?.ShippingAccountCode, payment.StorefrontId,
                    ossTax: payment.OssTaxShares); // ADR-0063 § 16: each destination's OSS VAT to its own account
                // A genuinely $0 order (e.g. a usage-metered product with no upfront price and no shipping)
                // moves no money, so the sale entry has no lines — don't persist an empty journal entry.
                if (sale.Lines.Count > 0)
                {
                    db.JournalEntries.Add(sale);
                }

                if (orphan)
                {
                    // The order was cancelled before the money moved (ADR-0076, D1): the sale above makes the ledger match
                    // the provider, the refund gives the money back — and the cancelled order is never confirmed.
                    await cancelledOrders.RefundAsync(payment, "late_success", ct);
                }
                else
                {
                    await publisher.Publish(new PaymentSucceeded(payment.OrderId, payment.PaymentIntentId, payment.AmountMinor), ct);
                }

                break;

            case PaymentWebhookKind.PaymentFailed when payment.Status == PaymentStatus.Pending:
                payment.Status = PaymentStatus.Failed;
                outcome = "failed";
                await PublishFailedUnlessCancelledAsync(payment, ev.FailureReason ?? "failed", ct);
                break;

            // payment_intent.canceled: the authorization was voided before it settled. Only a still-pending
            // payment can be voided; a captured one goes through the dispute/refund paths instead.
            case PaymentWebhookKind.PaymentVoided when payment.Status == PaymentStatus.Pending:
                payment.Status = PaymentStatus.Voided;
                outcome = "voided";
                await PublishFailedUnlessCancelledAsync(payment, ev.FailureReason ?? "voided", ct);
                break;

            // A dispute opened / funds were withdrawn. ChargebackOpened is the legacy alias. All three book
            // the reversal exactly once (idempotent on Payment.ChargebackReference) and flag Disputed.
            case PaymentWebhookKind.DisputeCreated:
                await EnsureDisputeReversedAsync(payment, ev, DisputeStatus.Created, ct);
                break;
            case PaymentWebhookKind.ChargebackOpened:
            case PaymentWebhookKind.DisputeFundsWithdrawn:
                await EnsureDisputeReversedAsync(payment, ev, DisputeStatus.FundsWithdrawn, ct);
                break;

            // A status-only update (e.g. under review) — track the sub-status, move no money.
            case PaymentWebhookKind.DisputeUpdated:
                payment.DisputeStatus = DisputeStatus.UnderReview;
                if (ev.ProviderDisputeId is { Length: > 0 } upDp) payment.ProviderDisputeId = upDp;
                break;

            // Funds reinstated / dispute won: reverse the chargeback reversal so the sale stands again.
            case PaymentWebhookKind.DisputeFundsReinstated:
                await ReinstateDisputeAsync(payment, DisputeStatus.FundsReinstated, ct);
                break;
            case PaymentWebhookKind.DisputeClosedWon:
                await ReinstateDisputeAsync(payment, DisputeStatus.Won, ct);
                break;

            // Dispute lost — the merchant lost the case as the final outcome: the payment becomes a
            // chargeback and a void payment record is created. The ledger reversal was booked on withdrawal
            // (ensured here in case we never saw that event).
            case PaymentWebhookKind.DisputeClosedLost:
                await LoseDisputeAsync(payment, ev, ct);
                break;
        }

        await CommitAsync(dedupeKey, parked, ct);
        if (outcome is not null)
        {
            PaymentOutcomeMetrics.RecordPayment(outcome);
        }

        return WebhookOutcome.Processed;
    }

    /// <summary>
    /// Commits the processed event — its inbox row, whatever it booked, and the removal of its parked row when an earlier
    /// delivery was deferred — then primes the fast-path. Only after the commit, so Redis never claims an event is
    /// processed that Postgres didn't record.
    /// </summary>
    private async Task CommitAsync(string dedupeKey, UnmatchedWebhookEvent? parked, CancellationToken ct)
    {
        if (parked is not null)
        {
            db.UnmatchedWebhookEvents.Remove(parked);
        }

        await db.SaveChangesAsync(ct);
        await dedupe.MarkProcessedAsync(dedupeKey, DedupeTtl, ct);

        if (parked is not null)
        {
            logger.LogInformation(
                "Webhook {EventId} for intent {Intent} matched on delivery {Attempts}, {Delay} after its first delivery",
                parked.EventId, parked.PaymentIntentId, parked.Attempts + 1, time.GetUtcNow() - parked.FirstSeenAt);
            PaymentWebhookMetrics.Record("resolved");
            PaymentWebhookMetrics.RecordBacklog(await db.UnmatchedWebhookEvents.CountAsync(ct));
        }
    }

    /// <summary>
    /// Tells the checkout saga its payment failed — unless the order is already cancelled (ADR-0076): its saga has finished,
    /// so there is nobody left to tell.
    /// </summary>
    private async Task PublishFailedUnlessCancelledAsync(Payment payment, string reason, CancellationToken ct)
    {
        if (!await cancelledOrders.IsCancelledAsync(payment.OrderId, ct))
        {
            await publisher.Publish(new PaymentFailed(payment.OrderId, payment.PaymentIntentId, reason), ct);
        }
    }

    /// <summary>
    /// Leaves an event unapplied because none of the secrets that signed it may change this payment (ADR-0092): every staged
    /// change (the inbox row, an attached intent id) is dropped, nothing is recorded, so the owning account's own delivery of
    /// the same event still applies it. Security-logged with ids only — a forged event, or another account's endpoint
    /// receiving the event too (several endpoints on one PSP account).
    /// </summary>
    private WebhookOutcome Refuse(PaymentWebhookEvent ev, WebhookSignature signature, Guid ownerTenant, Guid? ownerAccount)
    {
        db.ChangeTracker.Clear();
        LogSignerRefused(logger, ev.EventId, ev.Kind, ev.PaymentIntentId, ownerTenant, ownerAccount?.ToString() ?? "platform", signature.Describe());
        PaymentWebhookMetrics.RecordSignerRefused(ev.Kind.ToString());
        return WebhookOutcome.SignerRefused;
    }

    [LoggerMessage(EventId = 4206, EventName = "WebhookSignerRefused", Level = LogLevel.Warning,
        Message = "Security: webhook {EventId} ({Kind}) for intent {Intent} of tenant {TenantId} / account {AccountId} was signed only by secrets that may not change it ({Signers}); not applied")]
    private static partial void LogSignerRefused(
        ILogger logger, string eventId, PaymentWebhookKind kind, string intent, Guid tenantId, string accountId, string signers);

    /// <summary>The tenant of the renewal / usage charge attempt that created the intent, or null when it is no attempt's.</summary>
    private async Task<Guid?> ChargeAttemptTenantAsync(string paymentIntentId, CancellationToken ct) =>
        paymentIntentId is not { Length: > 0 }
            ? null
            : await db.SubscriptionChargeAttempts.Where(a => a.PaymentIntentId == paymentIntentId).Select(a => (Guid?)a.TenantId).FirstOrDefaultAsync(ct)
              ?? await db.UsageChargeAttempts.Where(a => a.PaymentIntentId == paymentIntentId).Select(a => (Guid?)a.TenantId).FirstOrDefaultAsync(ct);

    /// <summary>Whether the intent belongs to a subscription renewal or usage charge attempt (they have no Payment row until settled).</summary>
    private async Task<bool> IsChargeAttemptAsync(string paymentIntentId, CancellationToken ct) =>
        paymentIntentId is { Length: > 0 }
        && (await db.SubscriptionChargeAttempts.AnyAsync(a => a.PaymentIntentId == paymentIntentId, ct)
            || await db.UsageChargeAttempts.AnyAsync(a => a.PaymentIntentId == paymentIntentId, ct));

    /// <summary>
    /// An event whose intent is unknown (ADR-0075). Within the retry window since its first delivery it is parked, NOT
    /// recorded in the inbox, and answered <see cref="WebhookOutcome.Deferred"/> so the provider redelivers it — the intent
    /// id is normally written seconds later. Past the window it is accepted unmatched: recorded, so it stops coming back,
    /// and error-logged + counted, because it may be a captured payment that never reached its order.
    /// </summary>
    private async Task<WebhookOutcome> DeferOrAcceptAsync(
        PaymentWebhookEvent ev, WebhookInboxEntry inbox, UnmatchedWebhookEvent? parked, string dedupeKey, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var firstSeenAt = parked?.FirstSeenAt ?? now;
        var attempts = (parked?.Attempts ?? 0) + 1;

        if (now - firstSeenAt < UnmatchedRetryWindow)
        {
            db.Entry(inbox).State = EntityState.Detached; // not processed: the provider must deliver it again
            if (parked is null)
            {
                db.UnmatchedWebhookEvents.Add(new UnmatchedWebhookEvent
                {
                    EventId = ev.EventId,
                    PaymentIntentId = ev.PaymentIntentId,
                    Kind = ev.Kind,
                    FirstSeenAt = now,
                    LastSeenAt = now,
                    Attempts = 1,
                });
            }
            else
            {
                parked.LastSeenAt = now;
                parked.Attempts = attempts;
            }

            var expired = await PurgeExpiredAsync(ev.EventId, now, ct);
            await db.SaveChangesAsync(ct);
            logger.LogWarning(
                "No payment for intent {Intent} yet; webhook {EventId} ({Kind}) deferred for redelivery (delivery {Attempts}, first {FirstSeenAt:O})",
                ev.PaymentIntentId, ev.EventId, ev.Kind, attempts, firstSeenAt);
            PaymentWebhookMetrics.Record("deferred");
            PaymentWebhookMetrics.Record("expired", expired);
            PaymentWebhookMetrics.RecordBacklog(await db.UnmatchedWebhookEvents.CountAsync(ct));
            return WebhookOutcome.Deferred;
        }

        // The retry window is over: record it (inbox row stays tracked) so the provider stops redelivering.
        if (parked is not null)
        {
            db.UnmatchedWebhookEvents.Remove(parked);
        }

        await db.SaveChangesAsync(ct);
        await dedupe.MarkProcessedAsync(dedupeKey, DedupeTtl, ct);
        logger.LogError(
            "Webhook {EventId} ({Kind}) for intent {Intent} never matched a payment within {Window} of its first delivery ({FirstSeenAt:O}, {Attempts} deliveries); recorded UNMATCHED — reconcile it with the provider",
            ev.EventId, ev.Kind, ev.PaymentIntentId, UnmatchedRetryWindow, firstSeenAt, attempts);
        PaymentWebhookMetrics.Record("accepted");
        PaymentWebhookMetrics.RecordBacklog(await db.UnmatchedWebhookEvents.CountAsync(ct));
        return WebhookOutcome.AcceptedUnmatched;
    }

    /// <summary>
    /// Drops parked events the provider stopped redelivering (unseen for a whole retry window), error-logging each one:
    /// like an accepted one, it may be a payment that never reached its order. Bounded per call; keeps the table to the
    /// live backlog without a job.
    /// </summary>
    private async Task<int> PurgeExpiredAsync(string currentEventId, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - UnmatchedRetryWindow;
        var expired = await db.UnmatchedWebhookEvents
            .Where(u => u.LastSeenAt < cutoff && u.EventId != currentEventId)
            .OrderBy(u => u.LastSeenAt)
            .Take(PurgeBatch)
            .ToListAsync(ct);
        foreach (var gone in expired)
        {
            logger.LogError(
                "Webhook {EventId} ({Kind}) for intent {Intent} stopped being redelivered without ever matching a payment (first {FirstSeenAt:O}, last {LastSeenAt:O}, {Attempts} deliveries); purged UNMATCHED — reconcile it with the provider",
                gone.EventId, gone.Kind, gone.PaymentIntentId, gone.FirstSeenAt, gone.LastSeenAt, gone.Attempts);
        }

        db.UnmatchedWebhookEvents.RemoveRange(expired);
        return expired.Count;
    }

    /// <summary>
    /// Books the dispute reversal exactly once (idempotent on <see cref="Payment.ChargebackReference"/>:
    /// <c>{orderId}:chargeback</c>, or <c>{chargeReference}:chargeback</c> for a renewal / usage charge — unique in the
    /// ledger, so a concurrent delivery that also found none loses at the commit, ADR-0094) and
    /// flips the payment to <see cref="PaymentStatus.Disputed"/> with the given sub-status. Safe to call from
    /// created / funds-withdrawn / (legacy) chargeback-opened events and from the lost path — only the first
    /// call posts the journal entry and publishes <see cref="PaymentDisputed"/>.
    /// </summary>
    private async Task EnsureDisputeReversedAsync(Payment payment, PaymentWebhookEvent ev, DisputeStatus subStatus, CancellationToken ct)
    {
        payment.DisputeStatus = subStatus;
        if (ev.ProviderDisputeId is { Length: > 0 } dp) payment.ProviderDisputeId = dp;

        var reference = payment.ChargebackReference;
        var alreadyReversed = await db.JournalEntries.AnyAsync(e => e.Reference == reference, ct);

        // Only a captured (or already-disputed) payment has anything to reverse.
        if (payment.Status is not (PaymentStatus.Succeeded or PaymentStatus.Disputed))
        {
            logger.LogWarning("Dispute for order {OrderId} on a {Status} payment; sub-status only", payment.OrderId, payment.Status);
            return;
        }

        if (alreadyReversed)
        {
            payment.Status = PaymentStatus.Disputed; // idempotent: reversal already booked
            return;
        }

        // Reverse only what's still standing — a partial refund may already have clawed some back.
        var disputedGross = payment.AmountMinor - payment.RefundedMinor;
        if (disputedGross <= 0)
        {
            logger.LogWarning("Dispute for order {OrderId}: nothing un-refunded remains; status only", payment.OrderId);
            payment.Status = PaymentStatus.Disputed;
            return;
        }

        var accounts = payment.StorefrontId is { } sid
            ? await db.StorefrontLedgerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.StorefrontId == sid, ct)
            : null;
        // The chargeback reverses everything still standing, so it takes the tax and shipping its earlier refunds left
        // (ADR-0077): read from their entries, it nets both to exactly zero whatever they were attributed or rounded to.
        var before = await PaymentReversals.BeforeAsync(db, payment, accounts, ct);
        var (tax, shipping) = ReversalSplit.For(
            payment.AmountMinor, payment.TaxMinor, payment.ShippingMinor, disputedGross, null, null, final: true, before);
        // ADR-0063 § 16: the chargeback reverses everything still standing, so each OSS account gives back exactly its remainder.
        var ossReversal = await OssTaxReversals.ForAsync(db, payment, accounts?.TaxAccountCode, tax, final: true, ct);
        db.JournalEntries.Add(Ledger.Chargeback(
            payment.OrderId, disputedGross, tax, ev.FeeMinor, payment.Currency, time.GetUtcNow(),
            payment.MethodKind, payment.Provider, accounts?.RevenueAccountCode, accounts?.TaxAccountCode, accounts?.ReceivableAccountCode,
            shipping, accounts?.ShippingAccountCode, payment.StorefrontId, reference,
            payment.Kind == PaymentKind.Order ? null : $"Chargeback of charge {payment.ChargeReference} via {payment.MethodKind}",
            ossReversal));
        payment.Status = PaymentStatus.Disputed;
        await publisher.Publish(new PaymentDisputed(payment.OrderId, payment.PaymentIntentId, disputedGross, payment.ChargeReference), ct);
    }

    /// <summary>
    /// The merchant won / funds were reinstated: reverse the earlier chargeback entry (idempotent on the
    /// <c>{ChargebackReference}-reinstate</c> reference) so the sale stands again, and restore the payment to
    /// <see cref="PaymentStatus.Succeeded"/>.
    /// </summary>
    private async Task ReinstateDisputeAsync(Payment payment, DisputeStatus subStatus, CancellationToken ct)
    {
        payment.DisputeStatus = subStatus;

        var chargebackRef = payment.ChargebackReference;
        var reinstateRef = $"{chargebackRef}-reinstate";
        var chargeback = await db.JournalEntries.Include(e => e.Lines).SingleOrDefaultAsync(e => e.Reference == chargebackRef, ct);
        var alreadyReinstated = await db.JournalEntries.AnyAsync(e => e.Reference == reinstateRef, ct);
        if (chargeback is not null && !alreadyReinstated)
        {
            db.JournalEntries.Add(Ledger.ReverseOf(chargeback, reinstateRef, time.GetUtcNow()));
        }

        // Funds are back with the merchant → the payment stands again (unless already terminally lost).
        if (payment.Status == PaymentStatus.Disputed)
        {
            payment.Status = PaymentStatus.Succeeded;
        }
    }

    /// <summary>
    /// The dispute closed as lost — the terminal chargeback outcome: ensure the reversal is booked, move the
    /// payment to <see cref="PaymentStatus.Chargeback"/>, create the void payment record (idempotent per
    /// original payment), and publish <see cref="PaymentChargedBack"/>.
    /// </summary>
    private async Task LoseDisputeAsync(Payment payment, PaymentWebhookEvent ev, CancellationToken ct)
    {
        await EnsureDisputeReversedAsync(payment, ev, DisputeStatus.Lost, ct);
        payment.DisputeStatus = DisputeStatus.Lost;
        payment.Status = PaymentStatus.Chargeback;

        var chargedBack = payment.AmountMinor - payment.RefundedMinor;
        if (!await db.VoidPayments.AnyAsync(v => v.OriginalPaymentId == payment.Id, ct))
        {
            db.VoidPayments.Add(new VoidPayment
            {
                Id = Guid.CreateVersion7(),
                OriginalPaymentId = payment.Id,
                OrderId = payment.OrderId,
                PaymentIntentId = payment.PaymentIntentId,
                ProviderDisputeId = ev.ProviderDisputeId ?? payment.ProviderDisputeId,
                AmountMinor = chargedBack,
                Currency = payment.Currency,
                Reason = "dispute_lost",
                CreatedAt = time.GetUtcNow(),
            });
        }

        await publisher.Publish(new PaymentChargedBack(payment.OrderId, payment.PaymentIntentId, chargedBack, payment.ChargeReference), ct);
    }
}
