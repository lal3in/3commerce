using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Globalization;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Reference;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// Subscription lifecycle (mt7_3): set up at confirmation (the first period was paid with the order),
/// renew by charging the period via the resolved payment provider, mark past-due on failure, cancel.
/// <paramref name="publisher"/> is the scoped publish endpoint (bus outbox): what it publishes commits with the
/// renewal's own SaveChanges. <paramref name="audit"/> records the system's own money decisions (the automatic refund of a
/// charge for a closed period, audit E3) in the same unit of work.
/// </summary>
public sealed class SubscriptionService(
    PaymentsDbContext db, IPaymentProviderRegistry registry, PaymentModeResolver modeResolver, TimeProvider clock,
    ILogger<SubscriptionService> logger, IPublishEndpoint publisher, IAuditRecorder audit)
{
    /// <summary>The <c>payments_orphan_payment_refunded_total</c> trigger of a renewal charge that succeeded for a closed period.</summary>
    public const string ClosedPeriodTrigger = "renewal_period_closed";

    public async Task<Subscription> StartAsync(SubscriptionRequested m, CancellationToken ct)
    {
        var existing = await db.Subscriptions.FirstOrDefaultAsync(
            s => s.OrderId == m.OrderId && s.ProductId == m.ProductId && s.VariantId == m.VariantId, ct);
        if (existing is not null)
        {
            // Idempotent per (order, product, variant). The one exception is the quantity backfill
            // (subscription_quantity_backfill): a subscription set up before quantity was carried is stored as one unit at
            // one unit's price; the re-sent request carries the line's quantity and its correct renewal price.
            if (existing.CorrectLegacyQuantity(m.Quantity, m.PriceMinor, clock.GetUtcNow()))
            {
                logger.LogInformation(
                    "Subscription {SubscriptionId} re-priced for {Quantity} units: renewals now charge {PriceMinor} {Currency} (quantity backfill)",
                    existing.Id, existing.Quantity, existing.PriceMinor, existing.Currency);
                await db.SaveChangesAsync(ct);
            }

            return existing;
        }

        // Copy the instrument the order paid with so renewals can charge it off-session (a saved card or a
        // direct-debit mandate's payment method). Absent (e.g. a legacy order) → renewal falls back to the
        // host default account.
        var instrument = await db.Payments.AsNoTracking()
            .Where(p => p.OrderId == m.OrderId && p.Kind == PaymentKind.Order)
            .Select(p => new { p.ProviderCustomerId, p.ProviderPaymentMethodId })
            .FirstOrDefaultAsync(ct);

        var subscription = Subscription.Start(
            m.TenantId, m.OrderId, m.CustomerEmail, m.ProductId, m.VariantId, m.BillingPeriod, m.PriceMinor, m.Currency, clock.GetUtcNow(),
            instrument?.ProviderCustomerId, instrument?.ProviderPaymentMethodId, m.StorefrontId, m.TaxInclusive, m.TaxExempt,
            Math.Max(1, m.Quantity), // an older message omits Quantity (default 1); never fewer than one unit
            m.TaxScheme, m.TaxDestinationCountry); // ADR-0063 § 16: an OSS line renews at its destination's rate
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync(ct);
        return subscription;
    }

    /// <summary>
    /// An operator's Renew (admin): charge the subscription's current period now — the first attempt of a due period,
    /// or another attempt of a past-due one (a fresh attempt key, the same pinned amount). <paramref name="scenario"/> is
    /// honoured by the LocalMock rail only (the dev endpoint that drives a past-due renewal in E2E).
    /// </summary>
    public async Task<Subscription?> RenewAsync(Guid tenantId, Guid id, CancellationToken ct, MockScenario? scenario = null)
    {
        // Load the history so Renew() appends the next Sequence (n+1), not a duplicate first period.
        var subscription = await db.Subscriptions.Include(s => s.Renewals)
            .SingleOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct);
        if (subscription is null || subscription.Status == SubscriptionStatus.Cancelled)
        {
            return subscription; // a cancelled subscription is never charged (it used to be charged, then refused unbooked)
        }

        await ChargeRenewalAsync(subscription, clock.GetUtcNow(), SubscriptionChargeTrigger.Operator, ct, scenario: scenario);
        await db.SaveChangesAsync(ct);
        return subscription;
    }

    /// <summary>
    /// An operator's Renew from the admin (audit E3 / money F13): charge the current period now — but never a cancelled
    /// subscription (<see cref="SubscriptionRenewOutcome.Cancelled"/>, nothing charged), and a period that has not ended yet
    /// only with the operator's explicit <paramref name="billEarly"/> confirmation (<see cref="SubscriptionRenewOutcome.NotDue"/>
    /// otherwise). <paramref name="beforeCommit"/> runs after the charge and before the SaveChanges that commits its outcome
    /// (the renewal + ledger entry, or the dunning), so what it records — the operator's audit entry — commits in the SAME
    /// unit of work. Null when the subscription is not the tenant's.
    /// </summary>
    public async Task<SubscriptionRenewResult?> RenewForOperatorAsync(
        Guid tenantId, Guid id, bool billEarly, Func<Subscription, CancellationToken, Task> beforeCommit, CancellationToken ct)
    {
        var subscription = await db.Subscriptions.Include(s => s.Renewals)
            .SingleOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct);
        if (subscription is null)
        {
            return null;
        }

        if (subscription.Status == SubscriptionStatus.Cancelled)
        {
            return new SubscriptionRenewResult(subscription, SubscriptionRenewOutcome.Cancelled);
        }

        var now = clock.GetUtcNow();
        if (subscription.IsBillingEarly(now) && !billEarly)
        {
            return new SubscriptionRenewResult(subscription, SubscriptionRenewOutcome.NotDue);
        }

        await ChargeAndAdvanceAsync(subscription, now, SubscriptionChargeTrigger.Operator, finalRetry: false, scenario: null, ct);
        await beforeCommit(subscription, ct);
        await db.SaveChangesAsync(ct);
        return new SubscriptionRenewResult(subscription, SubscriptionRenewOutcome.Charged);
    }

    /// <summary>
    /// Auto-renew due subscriptions per storefront (jobmgr_2). Runs on a fine cadence; for each storefront with a due
    /// subscription or a due dunning retry, once its configured daily time has passed and it hasn't run today, renews
    /// every Active/Trialing subscription whose period has ended and retries every PastDue one whose scheduled retry
    /// (days 1, 3 and 7 after the first failure — <see cref="Subscription.ScheduledRetryDue"/>) has come, cancelling
    /// it when the final retry does not settle; then stamps the schedule so it fires at most once per storefront per
    /// day. Idempotent. Returns the number of subscriptions charged.
    /// </summary>
    public async Task<int> AutoRenewDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var timeOfDay = TimeOnly.FromDateTime(now.UtcDateTime);
        var firstRetry = now.AddDays(-Subscription.RetryDays[0]);

        var dueStorefronts = await db.Subscriptions.AsNoTracking()
            .Where(s => s.StorefrontId != null
                && ((s.CurrentPeriodEnd <= now && (s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Trialing))
                    || (s.Status == SubscriptionStatus.PastDue && s.DunningStartedAt != null && s.DunningStartedAt <= firstRetry)))
            .Select(s => s.StorefrontId!.Value)
            .Distinct()
            .ToListAsync(ct);

        var charged = 0;
        foreach (var storefrontId in dueStorefronts)
        {
            var schedule = await db.StorefrontBillingSchedules.SingleOrDefaultAsync(x => x.StorefrontId == storefrontId, ct);
            if (schedule is null)
            {
                schedule = StorefrontBillingSchedule.CreateDefault(storefrontId, now);
                db.StorefrontBillingSchedules.Add(schedule);
                // Committed now, deliberately: every renewal below commits on its own (see ChargeRenewalAsync), and
                // nothing else may be left pending to ride along with one of those commits.
                await db.SaveChangesAsync(ct);
            }

            if (!schedule.ShouldRunNow(today, timeOfDay))
            {
                continue;
            }

            var due = await db.Subscriptions.Include(s => s.Renewals)
                .Where(s => s.StorefrontId == storefrontId && s.CurrentPeriodEnd <= now
                    && (s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Trialing))
                .ToListAsync(ct);
            foreach (var subscription in due)
            {
                await ChargeRenewalAsync(subscription, now, SubscriptionChargeTrigger.Renewal, ct);
                charged++;
            }

            var pastDue = await db.Subscriptions.Include(s => s.Renewals)
                .Where(s => s.StorefrontId == storefrontId && s.Status == SubscriptionStatus.PastDue
                    && s.DunningStartedAt != null && s.DunningStartedAt <= firstRetry)
                .ToListAsync(ct);
            foreach (var subscription in pastDue)
            {
                if (subscription.ScheduledRetryDue(now) is { } retry)
                {
                    await ChargeRenewalAsync(subscription, now, SubscriptionChargeTrigger.ScheduledRetry, ct, finalRetry: retry.IsFinal);
                    charged++;
                }
            }

            schedule.MarkRan(today, now);
        }

        await db.SaveChangesAsync(ct);
        return charged;
    }

    /// <summary>
    /// The customer's own attempt from the storefront "complete payment" page (owner decision 2026-10-27): charge the
    /// past-due period now, ON-SESSION (the customer is present, so the bank may ask for 3-D Secure), optionally on
    /// another of their saved cards — which then becomes the card future renewals charge. A fresh attempt key, the
    /// period's pinned amount. Returns null when the subscription is not the customer's.
    /// </summary>
    public async Task<SubscriptionPayResult?> PayAsync(
        Guid tenantId, string email, Guid userId, Guid id, Guid? savedPaymentMethodId, CancellationToken ct, MockScenario? scenario = null)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var subscription = await db.Subscriptions.Include(s => s.Renewals)
            .SingleOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId && s.CustomerEmail == normalized, ct);
        if (subscription is null)
        {
            return null;
        }

        if (subscription.Status != SubscriptionStatus.PastDue)
        {
            return new SubscriptionPayResult(subscription, SubscriptionPayOutcome.NotPastDue, null, null);
        }

        var now = clock.GetUtcNow();
        if (savedPaymentMethodId is { } methodId)
        {
            // SavedPaymentMethods + PaymentCustomers are under FORCE RLS (ADR-0024): read the card in the customer's tenant scope.
            var method = await PaymentsTenantScope.RunAsync(db, tenantId, () => db.SavedPaymentMethods.AsNoTracking()
                .Where(m => m.Id == methodId && m.UserId == userId && m.TenantId == tenantId && m.State == SavedPaymentMethodState.Active)
                .Select(m => new
                {
                    m.ProviderPaymentMethodId,
                    ProviderCustomerId = db.PaymentCustomers.Where(c => c.Id == m.PaymentCustomerId).Select(c => c.ProviderCustomerId).FirstOrDefault(),
                })
                .SingleOrDefaultAsync(ct), ct, userId);
            if (method is null)
            {
                return new SubscriptionPayResult(subscription, SubscriptionPayOutcome.UnknownPaymentMethod, null, null);
            }

            subscription.ChangeInstrument(method.ProviderCustomerId, method.ProviderPaymentMethodId, now);
        }

        var response = await ChargeRenewalAsync(subscription, now, SubscriptionChargeTrigger.Customer, ct, scenario: scenario);
        var outcome = response?.Outcome switch
        {
            PaymentOutcome.Succeeded => SubscriptionPayOutcome.Paid,
            PaymentOutcome.RequiresAction => SubscriptionPayOutcome.RequiresAction,
            null => SubscriptionPayOutcome.ProviderUnavailable,
            _ => SubscriptionPayOutcome.Declined,
        };
        return new SubscriptionPayResult(
            subscription, outcome, response?.PaymentIntentId, outcome == SubscriptionPayOutcome.RequiresAction ? response?.ClientSecret : null);
    }

    /// <summary>
    /// A provider event says an attempt's PaymentIntent succeeded later (the customer finished 3-D Secure): settle that
    /// period exactly once — renew, history row, the pinned split posted. The caller (the webhook processor) owns the
    /// SaveChanges. Returns false when the intent is not a renewal attempt.
    /// </summary>
    public async Task<bool> SettleAttemptAsync(string paymentIntentId, CancellationToken ct)
    {
        var attempt = await db.SubscriptionChargeAttempts.SingleOrDefaultAsync(a => a.PaymentIntentId == paymentIntentId, ct);
        if (attempt is null)
        {
            return false;
        }

        if (attempt.SettledAt is not null)
        {
            return true; // already settled (the immediate answer, or an earlier delivery of the event)
        }

        var subscription = await db.Subscriptions.Include(s => s.Renewals).SingleAsync(s => s.Id == attempt.SubscriptionId, ct);
        if (subscription.Status == SubscriptionStatus.Cancelled || subscription.CurrentPeriodEnd != attempt.PeriodEnd)
        {
            // Money arrived for a period that is closed (cancelled, or settled by another attempt): never booked against the
            // wrong period, and never left at the provider unrecorded (audit E3 / money F14) — booked as a charge of its own,
            // then refunded in full through the one refund path (the ADR-0076 orphan pattern).
            await RefundClosedPeriodChargeAsync(subscription, attempt, paymentIntentId, ct);
            attempt.Outcome = nameof(PaymentOutcome.Succeeded);
            return true;
        }

        var now = clock.GetUtcNow();
        var accounts = await AccountsAsync(subscription.StorefrontId, ct);
        var tax = await PinRenewalTaxAsync(subscription, accounts, ct);
        await RenewAndPostAsync(subscription, tax, accounts, modeResolver.DefaultAccountForHost().Provider, paymentIntentId, now, ct);
        attempt.Outcome = nameof(PaymentOutcome.Succeeded);
        attempt.SettledAt = StoredTime.Of(now);
        return true;
    }

    /// <summary>
    /// Charge one renewal period and advance the aggregate; dun to PastDue when it does not settle — and COMMIT it.
    /// <para>
    /// Each renewal is its own unit of work, deliberately (ADR-0057 amendment, 2026-10-15): the provider call moves
    /// real money, so the period's outcome (advanced + history row + ledger entry, or PastDue) is made durable BEFORE
    /// the next customer's card is touched. The attempt (its key) and the period's pinned amount
    /// (<see cref="RecurringChargePin"/>) are committed BEFORE the provider call, so a crash or a thrown provider error
    /// leaves an UNANSWERED attempt whose key the next attempt reuses — the provider then de-duplicates rather than
    /// charging twice. Only an attempt the provider ANSWERED (Failed / RequiresAction / Cancelled) is followed by a
    /// fresh key (<c>{PeriodKey}-a{n}</c>, owner decision 2026-10-27), because a provider replays a reused key's result.
    /// The commit sits outside the dunning catch: a failure to record a SUCCESSFUL charge must abort the run (and be
    /// retried under the same key), never dun a customer who paid.
    /// </para>
    /// </summary>
    private async Task<PaymentResponse?> ChargeRenewalAsync(
        Subscription subscription, DateTimeOffset now, SubscriptionChargeTrigger trigger, CancellationToken ct,
        bool finalRetry = false, MockScenario? scenario = null)
    {
        var response = await ChargeAndAdvanceAsync(subscription, now, trigger, finalRetry, scenario, ct);
        await db.SaveChangesAsync(ct);
        return response;
    }

    private async Task<PaymentResponse?> ChargeAndAdvanceAsync(
        Subscription subscription, DateTimeOffset now, SubscriptionChargeTrigger trigger, bool finalRetry, MockScenario? scenario,
        CancellationToken ct)
    {
        try
        {
            // The period's tax is resolved BEFORE the charge, because on an exclusive (US) store it changes what is
            // charged: price + checkout's add-on tax (owner decision 2026-10-15, option A). Inclusive / 0% / exempt /
            // unknown-rate charge the price itself (see RenewalTax). The amount is PINNED to the PERIOD (persisted
            // before the first provider call): every attempt of the period — a retry after a failure, a crash, or a
            // rate change in between — charges the SAME amount.
            if (subscription.Status == SubscriptionStatus.Cancelled)
            {
                throw new SubscriptionRuleException("Cannot charge a cancelled subscription."); // before any provider call
            }

            var accounts = await AccountsAsync(subscription.StorefrontId, ct);
            var tax = await PinRenewalTaxAsync(subscription, accounts, ct);
            var account = modeResolver.DefaultAccountForHost();

            // An earlier attempt still waiting for 3-D Secure is cancelled at the provider before a new one is made, so the
            // customer cannot pay the same period twice (audit E3 / money F14). If the provider says that intent already
            // SUCCEEDED for this very period, the period is settled from it and nothing new is charged.
            if (await VoidOpenAttemptsAsync(subscription, forCharge: true, ct) is { } paid)
            {
                await RenewAndPostAsync(subscription, tax, accounts, account.Provider, paid.PaymentIntentId!, now, ct);
                paid.Outcome = nameof(PaymentOutcome.Succeeded);
                paid.SettledAt = StoredTime.Of(now);
                return new PaymentResponse(paid.PaymentIntentId!, null, PaymentOutcome.Succeeded, null);
            }

            var attempt = await BeginAttemptAsync(subscription, trigger, tax, now, ct);

            // When the subscription carries a stored instrument, charge it MERCHANT-INITIATED (off-session) so the
            // renewal doesn't re-trigger SCA — unless the customer is present on the pay page, where the bank may ask
            // for 3-D Secure (CustomerPresent → on-session).
            var response = await registry.Resolve(account).AuthorizeAsync(
                new PaymentRequest(
                    subscription.OrderId, tax.ChargeMinor, subscription.Currency,
                    attempt.IdempotencyKey, PaymentMethodKind.Card, account,
                    subscription.ProviderCustomerId, subscription.ProviderPaymentMethodId,
                    Scenario: scenario, CustomerPresent: trigger == SubscriptionChargeTrigger.Customer),
                ct);
            attempt.PaymentIntentId = response.PaymentIntentId;
            attempt.Outcome = response.Outcome.ToString();
            subscription.AttemptAnswered(now);

            // Only a SETTLED charge renews (owner decision 2026-10-27, ADR-0057 amendment). A Failed or RequiresAction
            // outcome (and a Cancelled one) took no money, so it goes down the dunning path: PastDue, the period does
            // NOT advance, no history row, no revenue, no tax.
            if (response.Outcome != PaymentOutcome.Succeeded)
            {
                await DunAsync(subscription, response, tax, trigger, finalRetry, now, ct);
                return response;
            }

            await RenewAndPostAsync(subscription, tax, accounts, account.Provider, response.PaymentIntentId, now, ct);
            attempt.SettledAt = StoredTime.Of(now);
            return response;
        }
        catch (Exception ex) when (ex is not SubscriptionRuleException)
        {
            // Unanswered (the provider threw, or something before it did): dunning, but no customer-visible failure —
            // no email; the attempt stays reusable (same key) and does not use up a scheduled retry.
            logger.LogWarning(ex, "Renewal of subscription {SubscriptionId} could not be charged; marked past-due", subscription.Id);
            subscription.MarkPastDue(now, SubscriptionChargeOutcomes.Error);
            return null;
        }
    }

    /// <summary>
    /// The attempt this charge is made under, COMMITTED before the provider is asked: the period's last attempt again
    /// when the provider never answered it (same key — the provider de-duplicates), else a new one with a fresh key.
    /// </summary>
    private async Task<SubscriptionChargeAttempt> BeginAttemptAsync(
        Subscription subscription, SubscriptionChargeTrigger trigger, RecurringChargeTaxResult tax, DateTimeOffset now, CancellationToken ct)
    {
        var last = await db.SubscriptionChargeAttempts
            .Where(a => a.SubscriptionId == subscription.Id && a.PeriodEnd == subscription.CurrentPeriodEnd)
            .OrderByDescending(a => a.Attempt)
            .FirstOrDefaultAsync(ct);
        if (last is { Outcome: SubscriptionChargeOutcomes.Pending })
        {
            return last;
        }

        var attempt = new SubscriptionChargeAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = subscription.TenantId,
            SubscriptionId = subscription.Id,
            PeriodEnd = subscription.CurrentPeriodEnd,
            Attempt = subscription.AttemptCount,
            IdempotencyKey = subscription.NextAttemptKey,
            Trigger = trigger,
            AmountMinor = tax.ChargeMinor,
            Currency = subscription.Currency,
            Outcome = SubscriptionChargeOutcomes.Pending,
            CreatedAt = StoredTime.Of(now),
        };
        subscription.KeyIssued(now);
        db.SubscriptionChargeAttempts.Add(attempt);
        await db.SaveChangesAsync(ct);
        return attempt;
    }

    private async Task RenewAndPostAsync(
        Subscription subscription, RecurringChargeTaxResult tax, StorefrontLedgerAccounts? accounts, string provider,
        string paymentIntentId, DateTimeOffset now, CancellationToken ct)
    {
        subscription.Renew(now, tax.ChargeMinor);
        // Renew() appended a new client-keyed SubscriptionRenewal to the TRACKED aggregate's nav.
        // DetectChanges infers such a child Modified (UPDATE → 0 rows → DbUpdateConcurrencyException),
        // so add it through the context directly to mark it Added (same trap as StorefrontEndpoints).
        var renewal = subscription.Renewals[^1];
        db.SubscriptionRenewals.Add(renewal);
        await PublishRenewalSettledAsync(subscription, renewal, tax, accounts, paymentIntentId, now, ct); // ADR-0063 P4b: once per renewed period

        // pay_renew_posts_revenue: a settled renewal records revenue in the ledger, attributed to the
        // subscription's storefront (ledger_sf) — before this, renewals charged the card but posted nothing.
        var sale = await PostRenewalRevenueAsync(subscription, renewal.Sequence, tax, accounts, provider, now, ct);

        // renewal_usage_refund_path: the settled renewal is a Payment of its own (kind Renewal, keyed by the entry's
        // reference, carrying its intent id and the tax that entry booked) — so the refund path, partial refunds and the
        // dispute webhooks (matched by intent) reach it. Same unit of work as the entry; nothing charged, nothing recorded.
        if (sale is not null && !await db.Payments.AnyAsync(p => p.ChargeReference == sale.Reference, ct))
        {
            db.Payments.Add(Payment.ForSettledCharge(
                PaymentKind.Renewal, subscription.TenantId, sale, accounts?.TaxAccountCode, subscription.OrderId, subscription.Id, paymentIntentId,
                tax.ChargeMinor, subscription.Currency, provider, subscription.StorefrontId,
                subscription.ProviderCustomerId, subscription.ProviderPaymentMethodId, now));
        }
    }

    /// <summary>
    /// A renewal attempt the provider answered without settling (Failed / RequiresAction / Cancelled): PastDue, period
    /// not advanced, nothing posted — and the customer is told (bus outbox: the event commits with the dunning, or not
    /// at all), unless they are on the pay page and see the answer there. RequiresAction asks them to authenticate
    /// (<see cref="SubscriptionRenewalActionRequired"/>); a decline says when it is retried
    /// (<see cref="SubscriptionPaymentFailed"/>); the FINAL scheduled retry not settling cancels the subscription
    /// (<see cref="SubscriptionCancelledForNonPayment"/>).
    /// </summary>
    private async Task DunAsync(
        Subscription subscription, PaymentResponse response, RecurringChargeTaxResult tax, SubscriptionChargeTrigger trigger,
        bool finalRetry, DateTimeOffset now, CancellationToken ct)
    {
        subscription.MarkPastDue(now, response.Outcome.ToString());
        logger.LogWarning(
            "Renewal of subscription {SubscriptionId} for period ending {PeriodEnd:O} was not settled ({Outcome}, {ErrorCode}, {Trigger}); marked past-due, period not advanced",
            subscription.Id, subscription.CurrentPeriodEnd, response.Outcome, response.Error?.Code, trigger);

        if (finalRetry)
        {
            subscription.Cancel(now);
            logger.LogWarning("Subscription {SubscriptionId} cancelled for non-payment after its final retry", subscription.Id);
            await publisher.Publish(new SubscriptionCancelledForNonPayment(
                subscription.TenantId, subscription.Id, subscription.StorefrontId, subscription.CustomerEmail,
                tax.ChargeMinor, subscription.Currency, subscription.CurrentPeriodEnd), ct);
            return;
        }

        if (trigger == SubscriptionChargeTrigger.Customer)
        {
            return; // the customer is on the pay page and sees the answer there
        }

        if (response.Outcome == PaymentOutcome.RequiresAction)
        {
            await publisher.Publish(new SubscriptionRenewalActionRequired(
                subscription.TenantId, subscription.Id, subscription.StorefrontId, subscription.CustomerEmail,
                tax.ChargeMinor, subscription.Currency, subscription.CurrentPeriodEnd, subscription.NextRetryAt, subscription.CancelsAfter), ct);
        }
        else
        {
            await publisher.Publish(new SubscriptionPaymentFailed(
                subscription.TenantId, subscription.Id, subscription.StorefrontId, subscription.CustomerEmail,
                tax.ChargeMinor, subscription.Currency, subscription.CurrentPeriodEnd, subscription.NextRetryAt, subscription.CancelsAfter), ct);
        }
    }

    /// <summary>
    /// Book the renewal's revenue to the storefront's own ledger accounts (mirrors the order-sale posting in
    /// PaymentEventProcessor): a receivable-bridged Sale for the period price to <c>revenue.store-{id}</c> /
    /// <c>tax.store-{id}</c> / <c>cash.store-{id}.{provider}</c>. The reference <c>renew-{id}-{sequence}</c> is
    /// idempotency-distinct from the order's own sale entry and from other periods, so a redelivered renewal
    /// never double-posts.
    /// <para>
    /// Tax (ADR-0063 P4): the regime is the subscription's snapshot (<see cref="Subscription.TaxInclusive"/>,
    /// what its price MEANS), the rate is the storefront's rate in force NOW (rates change by law; the tax point
    /// is each period's supply), and the arithmetic is checkout's (<see cref="RecurringChargeTax"/>), resolved
    /// before the charge by <see cref="RenewalTax"/> and pinned per period (<see cref="RecurringChargePin"/>). Inclusive: net + contained tax, gross = the price.
    /// Exclusive (owner decision 2026-10-15, option A): net = the price, tax = the added tax, gross = what was
    /// charged (price + tax) — the same split checkout posts for the first period.
    /// </para>
    /// </summary>
    private async Task<JournalEntry?> PostRenewalRevenueAsync(
        Subscription subscription, int sequence, RecurringChargeTaxResult tax, StorefrontLedgerAccounts? accounts,
        string provider, DateTimeOffset now, CancellationToken ct)
    {
        var reference = $"renew-{subscription.Id}-{sequence}";
        if (await db.JournalEntries.AnyAsync(e => e.Reference == reference, ct))
        {
            return null; // already posted for this period
        }

        var sale = Ledger.Sale(
            subscription.OrderId, tax.ChargeMinor, tax.TaxMinor, 0, subscription.Currency, now,
            PaymentMethodKind.Card, provider, accounts?.RevenueAccountCode, accounts?.TaxAccountCode, accounts?.ReceivableAccountCode,
            0, accounts?.ShippingAccountCode, subscription.StorefrontId, reference,
            $"Subscription renewal {subscription.Id} period {sequence}",
            // ADR-0063 § 16, per-destination OSS tax accounts: an OSS renewal's VAT is the destination's — sold under OSS or
            // re-decided after the threshold crossing (the pinned destination) — so it goes to that destination's OSS account
            // (the payment reads it back from this entry, and refunds reverse from there).
            OssRenewalTax(subscription, tax));
        if (sale.Lines.Count == 0)
        {
            return null; // a zero charge moves no money: no entry, no payment
        }

        db.JournalEntries.Add(sale);
        return sale;
    }

    /// <summary>
    /// ADR-0063 P4b: announce the settled renewal with the tax facts of exactly the split posted under
    /// <c>renew-{id}-{sequence}</c> (the pinned figures). Called once per <see cref="Subscription.Renew"/> — i.e. once per new
    /// <see cref="SubscriptionRenewal"/> row, unique per (subscription, sequence) — and published through the bus outbox, so
    /// it commits with that row and the ledger entry, or not at all: exactly one event per settled renewal, whether it
    /// settled off-session, on a dunning retry, on the pay page or later from the provider's success event. An unsettled
    /// attempt never reaches here (it duns).
    /// </summary>
    private Task PublishRenewalSettledAsync(
        Subscription subscription, SubscriptionRenewal renewal, RecurringChargeTaxResult tax, StorefrontLedgerAccounts? accounts,
        string paymentIntentId, DateTimeOffset now, CancellationToken ct)
    {
        var description = subscription.Quantity > 1
            ? FormattableString.Invariant(
                $"Subscription renewal — {subscription.Quantity} units, {renewal.PeriodStart:yyyy-MM-dd} to {renewal.PeriodEnd:yyyy-MM-dd}")
            : FormattableString.Invariant($"Subscription renewal — {renewal.PeriodStart:yyyy-MM-dd} to {renewal.PeriodEnd:yyyy-MM-dd}");
        // The scheme the period was PINNED under (ADR-0063 § 16) — the same destination the sale was posted to.
        var ossDestination = RenewalOssDestination(subscription, tax);
        var oss = ossDestination is not null;
        var export = subscription.ExportedFromEuVatArea;
        var facts = SettledChargeTax.For(
            tax, description, subscription.Quantity, subscription.TaxExempt || export,
            subscription.TaxInclusive ?? accounts?.TaxInclusive ?? false, oss ? null : accounts?.TaxRateBasisPoints, oss, export);
        return publisher.Publish(new SubscriptionRenewalSettled(
            subscription.TenantId, subscription.StorefrontId, subscription.Id, subscription.OrderId, subscription.CustomerEmail,
            subscription.ProductId, subscription.VariantId, renewal.Sequence, renewal.PeriodStart, renewal.PeriodEnd,
            $"renew-{subscription.Id}-{renewal.Sequence}", subscription.Currency, facts.NetMinor, facts.TaxMinor, facts.GrossMinor,
            facts.TaxInclusive, facts.Scheme, [facts.Line], StoredTime.Of(now), paymentIntentId,
            facts.Scheme is BuildingBlocks.Contracts.Tax.Facts.TaxScheme.Oss or BuildingBlocks.Contracts.Tax.Facts.TaxScheme.Export
                ? ossDestination ?? subscription.TaxDestinationCountry
                : null), ct);
    }

    /// <summary>
    /// The Member State a renewal period is an OSS supply in (ADR-0063 § 16), as PINNED with its amount: sold under OSS, or
    /// re-decided after the seller crossed the EUR 10,000 threshold (<see cref="RecurringChargeTaxResult.OssDestination"/>).
    /// A pin written before the destination was pinned falls back to the subscription's own OSS destination. Null = the
    /// period is a domestic supply. The posting and the settled facts both read it here, so they never disagree.
    /// </summary>
    private static string? RenewalOssDestination(Subscription subscription, RecurringChargeTaxResult tax) =>
        tax.OssDestination ?? subscription.OssDestination;

    /// <summary>The OSS part of a renewal's tax: all of it, in the destination it was charged at, when the period is an OSS supply.</summary>
    private static OssTaxSplit? OssRenewalTax(Subscription subscription, RecurringChargeTaxResult tax) =>
        RenewalOssDestination(subscription, tax) is { } destination ? OssTaxSplit.Single(destination, tax.TaxMinor) : null;

    /// <summary>The storefront's projected ledger accounts + tax terms (null for an unattributed subscription).</summary>
    private async Task<StorefrontLedgerAccounts?> AccountsAsync(Guid? storefrontId, CancellationToken ct) =>
        storefrontId is { } sid
            ? await db.StorefrontLedgerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.StorefrontId == sid, ct)
            : null;

    /// <summary>
    /// The tax of the period about to be charged, at the store's rate in force NOW — computed only on the first attempt
    /// of a period (then pinned, <see cref="RecurringChargePin"/>). Logged when the rate is unknown (<see cref="LogUnknownRate"/>).
    /// </summary>
    private RecurringChargeTaxResult RenewalTax(Subscription subscription, StorefrontLedgerAccounts? accounts, string? ossDestination)
    {
        var taxInclusive = subscription.TaxInclusive ?? accounts?.TaxInclusive ?? false;
        var (rate, taxedIn) = RenewalRate(subscription, accounts, ossDestination);
        var tax = RecurringChargeTax.For(
            subscription.PriceMinor, rate, taxInclusive, subscription.TaxExempt || subscription.ExportedFromEuVatArea);
        LogUnknownRate(logger, tax, taxInclusive, $"renew-{subscription.Id}", subscription.StorefrontId);
        return tax with { OssDestination = taxedIn };
    }

    /// <summary>
    /// The period's tax, pinned (<see cref="RecurringChargePin"/>) with the scheme it is charged under: the Member State it
    /// is taxed in under OSS travels on the pin (<see cref="RecurringChargeTaxResult.OssDestination"/>), so the settled
    /// facts — whenever the period settles — report the scheme the amount was computed for.
    /// </summary>
    private async Task<RecurringChargeTaxResult> PinRenewalTaxAsync(
        Subscription subscription, StorefrontLedgerAccounts? accounts, CancellationToken ct)
    {
        var ossDestination = subscription.OssDestination ?? await ThresholdOssDestinationAsync(subscription, accounts, ct);
        return await RecurringChargePin.PinAsync(db, clock, subscription.PeriodKey, () => RenewalTax(subscription, accounts, ossDestination), ct);
    }

    /// <summary>
    /// ADR-0063 § 16, OSS threshold crossing: a subscription sold as a <c>Domestic</c> supply into ANOTHER Member State —
    /// the seller was at or under the EUR 10,000 threshold at checkout, so it was taxed at the home rate — is re-decided at
    /// each renewal (Art. 59c applies per supply, and each period is a new supply, § 7.1). Returns its destination when
    /// the seller's running total (<see cref="EuDistanceSaleCopy"/>, Ordering's total copied through events) is now over
    /// the threshold — preceding year strictly over, or the current year plus THIS renewal's value (net of VAT at the home
    /// rate, as checkout measures it) over — else null (the renewal stays Domestic). The home is the storefront's
    /// projected jurisdiction; an exempt line, a home-country or non-EU destination, an older subscription (no scheme)
    /// and a store without a configured EU jurisdiction are never re-decided.
    /// </summary>
    private async Task<string?> ThresholdOssDestinationAsync(
        Subscription subscription, StorefrontLedgerAccounts? accounts, CancellationToken ct)
    {
        if (subscription.TaxScheme != BuildingBlocks.Contracts.Tax.Facts.TaxScheme.Domestic || subscription.TaxExempt || accounts is null
            || OssThreshold.CrossBorderDestination(accounts.TaxJurisdiction, subscription.TaxDestinationCountry) is not { } destination)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var taxInclusive = subscription.TaxInclusive ?? accounts.TaxInclusive;
        var saleNetMinor = RecurringChargeTax.For(subscription.PriceMinor, accounts.TaxRateBasisPoints, taxInclusive).NetMinor;
        var turnover = await TurnoverAsync(subscription.TenantId, now, ct);
        if (!OssThreshold.Exceeded(subscription.Currency, turnover, saleNetMinor))
        {
            return null;
        }

        logger.LogInformation(
            "Renewal of subscription {SubscriptionId}: the seller is over the EU distance-sales threshold ({Previous}/{Current} EUR minor, {Currency} renewal of {Net}); taxed under OSS in {Destination}",
            subscription.Id, turnover.PreviousYearMinorEur, turnover.CurrentYearMinorEur, subscription.Currency, saleNetMinor, destination);
        return destination;
    }

    /// <summary>The seller's EUR distance-sales turnover for the preceding and the current UTC calendar year (Payments' copy).</summary>
    private async Task<EuDistanceTurnover> TurnoverAsync(Guid tenantId, DateTimeOffset now, CancellationToken ct)
    {
        var year = now.UtcDateTime.Year;
        var totals = await db.EuDistanceSaleCopies.AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.Currency == "EUR" && (s.Year == year || s.Year == year - 1))
            .GroupBy(s => s.Year)
            .Select(g => new { Year = g.Key, NetMinor = g.Sum(s => s.NetMinor) })
            .ToListAsync(ct);
        return new EuDistanceTurnover(
            totals.Where(t => t.Year == year - 1).Sum(t => t.NetMinor),
            totals.Where(t => t.Year == year).Sum(t => t.NetMinor));
    }

    /// <summary>
    /// The rate a renewal is charged at (ADR-0063 § 7.1: the rate in force at the charge, never the purchase rate), and the
    /// Member State it is taxed in under OSS (null for the storefront's rate). The storefront's projected rate — unless the
    /// period is an OSS supply (<paramref name="ossDestination"/>: sold under OSS, owner decision 2026-11-06, or re-decided
    /// after the seller crossed the threshold): then its DESTINATION's standard rate on the charge's local date
    /// (<see cref="EuStandardVatRates"/>, Payments' copy of Ordering's table). It is resolved before the first attempt and
    /// pinned with the period's amount, so a retry or a rate change in between never re-prices the period. A destination
    /// the table does not know falls back to the storefront's rate with an error (never a guessed rate; it would have been
    /// caught at checkout).
    /// </summary>
    private (int? Rate, string? OssDestination) RenewalRate(
        Subscription subscription, StorefrontLedgerAccounts? accounts, string? ossDestination)
    {
        if (ossDestination is { } destination
            && EuStandardVatRates.StandardRateAt(destination, clock.GetUtcNow()) is { } destinationRate)
        {
            return (destinationRate, destination);
        }

        if (subscription.TaxScheme == BuildingBlocks.Contracts.Tax.Facts.TaxScheme.Oss)
        {
            logger.LogError(
                "Renewal of OSS subscription {SubscriptionId}: destination {Destination} has no EU standard rate; charging the storefront's rate",
                subscription.Id, subscription.TaxDestinationCountry);
        }

        return (accounts?.TaxRateBasisPoints, null);
    }

    /// <summary>
    /// A renewal/usage charge whose storefront rate is not projected (a projection written before the rate was
    /// carried, or no storefront) charges the BARE price and posts no tax — never a guessed rate, and never a
    /// skipped or dunned renewal for want of our own read model (owner decision 2026-10-15). On an exclusive store
    /// that under-collects the tax the merchant owes, so it is logged as an error; on an inclusive store only the
    /// split is missing (the gross is right), a warning. It heals as soon as the store's config is re-published
    /// (saving the storefront in admin re-sends StorefrontConfigChanged).
    /// </summary>
    internal static void LogUnknownRate(ILogger logger, RecurringChargeTaxResult tax, bool taxInclusive, string reference, Guid? storefrontId)
    {
        if (tax.Basis != RecurringChargeTaxBasis.Unknown)
        {
            return;
        }

        if (taxInclusive)
        {
            logger.LogWarning(
                "Charge {Reference}: storefront {StorefrontId} has no projected tax rate; charging {ChargeMinor} and posting no tax split",
                reference, storefrontId, tax.ChargeMinor);
        }
        else
        {
            logger.LogError(
                "Charge {Reference}: storefront {StorefrontId} has no projected tax rate; charging the bare price {ChargeMinor} WITHOUT the added tax (under-collected) — re-publish the storefront config",
                reference, storefrontId, tax.ChargeMinor);
        }
    }

    /// <summary>
    /// An operator's Cancel: no further renewals, and any attempt still waiting for 3-D Secure is cancelled at the provider
    /// (a success that still arrives is refunded, <see cref="SettleAttemptAsync"/>). <paramref name="beforeCommit"/> (the
    /// operator's audit entry) commits in the same SaveChanges as the cancellation.
    /// </summary>
    public async Task<Subscription?> CancelAsync(
        Guid tenantId, Guid id, CancellationToken ct, Func<Subscription, CancellationToken, Task>? beforeCommit = null)
    {
        var subscription = await db.Subscriptions.SingleOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct);
        if (subscription is null)
        {
            return null;
        }

        await CancelAndVoidAsync(subscription, ct);
        if (beforeCommit is not null)
        {
            await beforeCommit(subscription, ct);
        }

        await db.SaveChangesAsync(ct);
        return subscription;
    }

    /// <summary>
    /// Cancel <paramref name="subscription"/> (tracked) and cancel its attempts still waiting for 3-D Secure at the provider.
    /// The caller saves. Idempotent: a cancelled subscription with no open attempt changes nothing at the provider.
    /// </summary>
    public async Task CancelAndVoidAsync(Subscription subscription, CancellationToken ct)
    {
        await VoidOpenAttemptsAsync(subscription, forCharge: false, ct);
        if (subscription.Status != SubscriptionStatus.Cancelled)
        {
            subscription.Cancel(clock.GetUtcNow());
        }
    }

    /// <summary>
    /// Cancels, at the provider, every attempt of <paramref name="subscription"/> still waiting for the customer (3-D Secure,
    /// RequiresAction) — so an old intent can no longer be paid after a new attempt was made or the subscription ended
    /// (audit E3 / money F14; <see cref="IPaymentProvider.CancelAsync"/>, ADR-0076). A cancelled intent's attempt becomes
    /// <c>Cancelled</c>. The caller saves.
    /// <para>
    /// <paramref name="forCharge"/> (a new attempt is about to charge): an intent the provider reports as already SUCCEEDED
    /// for the CURRENT period is returned, so the caller settles the period from it instead of charging again; one the
    /// provider cannot cancel yet (still processing) aborts the charge (thrown — the attempt is not made, the period stays
    /// past due without a customer-visible failure). Otherwise (a cancellation) both are left to the provider's final
    /// event: a success for a closed period is booked and refunded (<see cref="SettleAttemptAsync"/>).
    /// </para>
    /// </summary>
    private async Task<SubscriptionChargeAttempt?> VoidOpenAttemptsAsync(Subscription subscription, bool forCharge, CancellationToken ct)
    {
        var open = await db.SubscriptionChargeAttempts
            .Where(a => a.SubscriptionId == subscription.Id && a.SettledAt == null && a.PaymentIntentId != null
                && a.Outcome == nameof(PaymentOutcome.RequiresAction))
            .OrderBy(a => a.CreatedAt)
            .ToListAsync(ct);
        if (open.Count == 0)
        {
            return null;
        }

        var provider = registry.Resolve(modeResolver.DefaultAccountForHost());
        SubscriptionChargeAttempt? paid = null;
        foreach (var attempt in open)
        {
            var result = await provider.CancelAsync(attempt.PaymentIntentId!, $"void-{attempt.IdempotencyKey}", ct);
            switch (result.Outcome)
            {
                case PaymentCancelOutcome.Cancelled:
                    attempt.Outcome = nameof(PaymentOutcome.Cancelled);
                    logger.LogInformation(
                        "Renewal attempt {Key} of subscription {SubscriptionId}: intent {Intent} cancelled at the provider (no longer payable)",
                        attempt.IdempotencyKey, subscription.Id, attempt.PaymentIntentId);
                    break;
                case PaymentCancelOutcome.AlreadySucceeded when forCharge && attempt.PeriodEnd == subscription.CurrentPeriodEnd:
                    paid ??= attempt;
                    break;
                case PaymentCancelOutcome.NotCancellable when forCharge:
                    throw new InvalidOperationException(
                        $"Renewal attempt {attempt.IdempotencyKey} of subscription {subscription.Id} is still being processed by the provider; not charging again");
                default:
                    logger.LogWarning(
                        "Renewal attempt {Key} of subscription {SubscriptionId}: intent {Intent} could not be cancelled ({Outcome}); its final event decides",
                        attempt.IdempotencyKey, subscription.Id, attempt.PaymentIntentId, result.Outcome);
                    break;
            }
        }

        return paid;
    }

    /// <summary>The charge reference of a renewal attempt that succeeded for a period already closed — never a period's own <c>renew-{id}-{sequence}</c>.</summary>
    public static string ClosedPeriodChargeReference(Guid subscriptionId, Guid attemptId) =>
        FormattableString.Invariant($"renew-{subscriptionId}-late-{attemptId:N}");

    /// <summary>Whether <paramref name="chargeReference"/> is a closed-period charge (<see cref="ClosedPeriodChargeReference"/>): its refund ends nothing.</summary>
    public static bool IsClosedPeriodCharge(string? chargeReference) =>
        chargeReference is not null && chargeReference.StartsWith("renew-", StringComparison.Ordinal)
        && chargeReference.Contains("-late-", StringComparison.Ordinal);

    /// <summary>
    /// A renewal attempt's intent succeeded although its period is closed — settled by another attempt, or the subscription
    /// was cancelled (audit E3 / money F14, decision D1). The provider holds the customer's money, so the ledger must show it:
    /// the charge is booked as a Sale of its own (<see cref="ClosedPeriodChargeReference"/>) with a <see cref="Payment"/> of kind
    /// Renewal (the refund path's handle), and in the same unit of work (bus outbox) its full refund is requested under a
    /// DERIVED refund id (<see cref="CancelledOrderPayments.RefundIdFor"/>), audited and counted
    /// (<c>payments_orphan_payment_refunded_total{trigger="renewal_period_closed"}</c>). The period is not touched: no
    /// renewal row, no settled event, no invoice. Idempotent: a second delivery finds the payment and books nothing more.
    /// </summary>
    private async Task RefundClosedPeriodChargeAsync(
        Subscription subscription, SubscriptionChargeAttempt attempt, string paymentIntentId, CancellationToken ct)
    {
        var reference = ClosedPeriodChargeReference(subscription.Id, attempt.Id);
        if (await db.Payments.AnyAsync(p => p.ChargeReference == reference, ct))
        {
            return; // already booked and its refund requested
        }

        var now = clock.GetUtcNow();
        var accounts = await AccountsAsync(subscription.StorefrontId, ct);
        var provider = modeResolver.DefaultAccountForHost().Provider;
        var gross = attempt.AmountMinor;
        // The split the period was pinned with (the amount this attempt charged); a pin that disagrees books no tax split.
        var pinned = await RecurringChargePin.PinnedAsync(db, subscription.PeriodKeyFor(attempt.PeriodEnd), ct);
        RecurringChargeTaxResult? tax = pinned is { } p && p.ChargeMinor == gross ? p : null;
        var sale = Ledger.Sale(
            subscription.OrderId, gross, tax?.TaxMinor ?? 0, 0, subscription.Currency, now,
            PaymentMethodKind.Card, provider, accounts?.RevenueAccountCode, accounts?.TaxAccountCode, accounts?.ReceivableAccountCode,
            0, accounts?.ShippingAccountCode, subscription.StorefrontId, reference,
            $"Subscription {subscription.Id}: charge for a closed period (attempt {attempt.IdempotencyKey}) — refunded automatically",
            tax is { } split ? OssRenewalTax(subscription, split) : null);
        if (sale.Lines.Count == 0)
        {
            return; // nothing was charged
        }

        db.JournalEntries.Add(sale);
        var payment = Payment.ForSettledCharge(
            PaymentKind.Renewal, subscription.TenantId, sale, accounts?.TaxAccountCode, subscription.OrderId, subscription.Id, paymentIntentId,
            gross, subscription.Currency, provider, subscription.StorefrontId,
            subscription.ProviderCustomerId, subscription.ProviderPaymentMethodId, now);
        db.Payments.Add(payment);

        var refundId = CancelledOrderPayments.RefundIdFor(payment.Id);
        var why = subscription.Status == SubscriptionStatus.Cancelled ? "the subscription was cancelled" : "the period was already paid";
        await publisher.Publish(
            new RefundRequested(
                refundId, subscription.OrderId, gross,
                $"Renewal charge for a closed period ({why}) — automatic refund", CancelledOrderPayments.RequestedBy,
                ChargeReference: reference, Kind: RefundKind.Cancellation, TenantId: subscription.TenantId),
            ct);
        await audit.RecordAsync(
            AuditCategories.Mutation(
                subscription.TenantId, actorId: null, actorRole: "system", "Payment", payment.Id.ToString(),
                CancelledOrderPayments.AuditAction,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Subscription {subscription.Id} charge {reference} for a closed period ({why}): refund {refundId} of {Money.Amount(gross, subscription.Currency)} {subscription.Currency} ({ClosedPeriodTrigger})")),
            ct);
        logger.LogWarning(
            "Renewal attempt {Key} of subscription {SubscriptionId} succeeded (intent {Intent}, {Amount} {Currency}) for a closed period ({Why}); booked as {Reference} and refunding it in full as {RefundId}",
            attempt.IdempotencyKey, subscription.Id, paymentIntentId, gross, subscription.Currency, why, reference, refundId);
        PaymentWebhookMetrics.RecordOrphanRefund(ClosedPeriodTrigger);
    }

    /// <summary>The signed-in customer's own subscription (tenant + email claims), or null — 404, never 403.</summary>
    public Task<Subscription?> GetForCustomerAsync(Guid tenantId, string email, Guid id, CancellationToken ct)
    {
        var normalized = email.Trim().ToLowerInvariant();
        return db.Subscriptions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId && s.CustomerEmail == normalized, ct);
    }

    /// <summary>What the current period charges — the pinned amount (price + any added tax) once it has been attempted.</summary>
    public async Task<long?> AmountDueAsync(Subscription subscription, CancellationToken ct) =>
        (await RecurringChargePin.PinnedAsync(db, subscription.PeriodKey, ct))?.ChargeMinor;

    /// <summary>A single subscription with its full renewal history (ordered by Sequence), or null.</summary>
    public async Task<Subscription?> GetAsync(Guid tenantId, Guid id, CancellationToken ct)
    {
        var subscription = await db.Subscriptions.AsNoTracking().Include(s => s.Renewals)
            .SingleOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct);
        return subscription;
    }

    public Task<List<Subscription>> ListAsync(Guid tenantId, string? email, CancellationToken ct)
    {
        var query = db.Subscriptions.AsNoTracking().Where(s => s.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(email))
        {
            var normalized = email.Trim().ToLowerInvariant();
            query = query.Where(s => s.CustomerEmail == normalized);
        }

        return query.OrderByDescending(s => s.CreatedAt).ToListAsync(ct);
    }
}
