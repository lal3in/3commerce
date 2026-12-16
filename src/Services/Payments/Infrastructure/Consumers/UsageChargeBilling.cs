using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Infrastructure.Consumers;

/// <summary>A usage charge Usage asked for (<see cref="UsageOverageCharge"/> / <see cref="UsageAutoLoadCharge"/>).</summary>
public sealed record UsageChargeRequest(
    Guid TenantId, Guid? StorefrontId, string CustomerEmail, UsageChargeKind Kind, MeterType Meter, long Quantity, long UnitPriceMinor,
    long PriceMinor, string Currency, string Reference, string Description);

/// <summary>
/// Charge + posting + dunning of a metered usage charge — the arrears overage (<see cref="UsageOverageChargeConsumer"/>)
/// and the prepaid auto-load (<see cref="UsageAutoLoadChargeConsumer"/>) bill identically (pay_usage_charges_post_revenue):
/// <list type="number">
/// <item>de-dupe on <c>reference</c> — a posted reference is never charged again, and a charge Payments already answered
/// is never re-charged by a redelivered request (its retries are the schedule's);</item>
/// <item>resolve the tax from the balance storefront's CURRENT regime + rate (the unit price is a storefront shelf price,
/// ADR-0038) with checkout's arithmetic (<see cref="RecurringChargeTax"/>, ADR-0063 P4), charging the amount itself on an
/// inclusive / 0% / unknown-rate store and the amount + the added tax on an exclusive (US) store (owner decision
/// 2026-10-15, option A) — PINNED to the reference on the first attempt (<see cref="RecurringChargePin"/>), so every
/// attempt sends the same amount;</item>
/// <item>charge the customer's DEFAULT saved card off-session (owner decision 2026-11-06, <c>jobmgr_3_settlement</c> —
/// <see cref="DefaultSavedCard"/>); an auto top-up with no card is skipped (<see cref="UsageAutoLoadSkipped"/>), never
/// attempted;</item>
/// <item>on a settled charge, post a receivable-bridged <see cref="Ledger.Sale"/> attributed to the storefront (net to
/// <c>revenue.store-{id}</c>, tax to <c>tax.store-{id}</c>, gross to <c>cash.store-{id}.{provider}</c>) and publish
/// <see cref="UsageChargeSettled"/> with its tax facts (ADR-0063 P4b) in the SAME unit of work;</item>
/// <item>on an unsettled one (Failed / RequiresAction / Cancelled) post nothing, dun it like a renewal
/// (<see cref="DunningSchedule"/>: days 1, 3 and 7, a fresh provider key per answered attempt, the same pinned amount, then
/// abandoned) and publish <see cref="UsageChargeFailed"/> — Usage reverses the optimistic credit / marks the overage unpaid,
/// Notifications emails the customer (owner decision 2026-10-27, <c>usage_charge_failure_feedback</c>).</item>
/// </list>
/// A usage charge has no ship-to, so it is never destination-exempt. <paramref name="publisher"/> is the scoped bus-outbox
/// endpoint: what it publishes commits with the outcome's SaveChanges, or not at all.
/// </summary>
public sealed class UsageChargeBilling(
    PaymentsDbContext db, IPaymentProviderRegistry registry, PaymentModeResolver modeResolver, TimeProvider time,
    ILogger<UsageChargeBilling> logger, IPublishEndpoint publisher)
{
    /// <summary>
    /// Usage's request: record the charge (once per reference) and make its first attempt — or, on a redelivery, nothing
    /// unless the last attempt was never answered by the provider (then it is retried under the SAME key, which the
    /// provider de-duplicates).
    /// </summary>
    public async Task ChargeAsync(UsageChargeRequest request, CancellationToken ct, MockScenario? scenario = null)
    {
        if (await db.JournalEntries.AnyAsync(e => e.Reference == request.Reference, ct))
        {
            return; // already charged + posted (also a charge settled before charges were recorded)
        }

        var charge = await db.UsageCharges.SingleOrDefaultAsync(c => c.Reference == request.Reference, ct);
        if (charge is null)
        {
            var now = time.GetUtcNow();
            charge = UsageCharge.Record(
                request.TenantId, request.StorefrontId, request.CustomerEmail, request.Kind, request.Meter, request.Quantity,
                request.UnitPriceMinor, request.PriceMinor, request.Currency, request.Reference, request.Description, now);
            db.UsageCharges.Add(charge);

            // The customer's DEFAULT saved card, charged off-session (owner decision 2026-11-06, jobmgr_3_settlement). An
            // auto top-up with no card is SKIPPED — never attempted, never dunned (nothing is owed) — and Usage takes back
            // its credit while the customer is emailed to add a card. An overage with no card is charged as before
            // (the host account, no instrument): the usage was consumed and the amount is owed either way.
            var card = await DefaultSavedCard.FindAsync(db, charge.TenantId, charge.CustomerEmail, ct);
            if (card is not null)
            {
                charge.UseInstrument(card.ProviderCustomerId, card.ProviderPaymentMethodId, now);
            }
            else if (charge.Kind == UsageChargeKind.AutoLoad)
            {
                await SkipAsync(charge, now, ct);
                return;
            }

            await db.SaveChangesAsync(ct);
        }
        else if (!(charge.Status == UsageChargeStatus.Pending
            || (charge.Status == UsageChargeStatus.PastDue && charge.LastFailureReason == SubscriptionChargeOutcomes.Error)))
        {
            logger.LogInformation(
                "Usage charge {Reference} re-requested while {Status}; nothing charged (retries follow the dunning schedule)",
                charge.Reference, charge.Status);
            return;
        }

        await AttemptAsync(charge, UsageChargeTrigger.Initial, finalRetry: false, ct, scenario: scenario);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The scheduled dunning retries (owner decision 2026-10-27): every past-due usage charge whose retry (days 1, 3 and 7
    /// after its first failure) has come is charged again under a fresh key with its pinned amount — each one committed on
    /// its own before the next is touched; the final one not settling abandons it. Returns the number retried.
    /// </summary>
    public async Task<int> RetryDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var firstRetry = now.AddDays(-DunningSchedule.RetryDays[0]);
        var pastDue = await db.UsageCharges
            .Where(c => c.Status == UsageChargeStatus.PastDue && c.DunningStartedAt != null && c.DunningStartedAt <= firstRetry)
            .OrderBy(c => c.DunningStartedAt)
            .ToListAsync(ct);

        var retried = 0;
        foreach (var charge in pastDue)
        {
            if (charge.ScheduledRetryDue(now) is { } retry)
            {
                await AttemptAsync(charge, UsageChargeTrigger.ScheduledRetry, retry.IsFinal, ct);
                await db.SaveChangesAsync(ct);
                retried++;
            }
        }

        return retried;
    }

    /// <summary>
    /// A provider event says a usage attempt's PaymentIntent succeeded later (e.g. the customer authenticated): settle the
    /// charge exactly once — posted and announced — even if it had been abandoned (the usage was consumed; the money is
    /// owed). Money for a charge that is already settled by another attempt is not booked twice: it is logged as an error
    /// naming the intent for a manual refund. Returns false when the intent is not a usage attempt.
    /// </summary>
    public async Task<bool> SettleAttemptAsync(string paymentIntentId, CancellationToken ct)
    {
        var attempt = await db.UsageChargeAttempts.SingleOrDefaultAsync(a => a.PaymentIntentId == paymentIntentId, ct);
        if (attempt is null)
        {
            return false;
        }

        if (attempt.SettledAt is not null)
        {
            return true; // already settled (the immediate answer, or an earlier delivery of the event)
        }

        var charge = await db.UsageCharges.SingleAsync(c => c.Id == attempt.UsageChargeId, ct);
        attempt.Outcome = nameof(PaymentOutcome.Succeeded);
        if (charge.Status == UsageChargeStatus.Settled)
        {
            logger.LogError(
                "Usage charge attempt {Key} succeeded at the provider but charge {Reference} was already settled; refund intent {Intent} manually",
                attempt.IdempotencyKey, charge.Reference, paymentIntentId);
            return true;
        }

        var tax = await RecurringChargePin.PinAsync(db, time, charge.Reference, () => ComputeTax(charge, null), ct);
        await SettleAsync(charge, attempt, tax, new PaymentResponse(paymentIntentId, null, PaymentOutcome.Succeeded), ct);
        return true;
    }

    /// <summary>The customer's own usage charge (tenant + email), or null — someone else's is never found (404, not 403).</summary>
    public Task<UsageCharge?> GetForCustomerAsync(Guid tenantId, string email, string reference, CancellationToken ct)
    {
        var normalized = email.Trim().ToLowerInvariant();
        return db.UsageCharges.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Reference == reference && c.TenantId == tenantId && c.CustomerEmail == normalized, ct);
    }

    /// <summary>The customer's usage charges that are owed and can be paid now (past due, or abandoned), oldest first.</summary>
    public Task<List<UsageCharge>> ListPayableForCustomerAsync(Guid tenantId, string email, CancellationToken ct)
    {
        var normalized = email.Trim().ToLowerInvariant();
        return db.UsageCharges.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.CustomerEmail == normalized
                && (c.Status == UsageChargeStatus.PastDue || c.Status == UsageChargeStatus.Abandoned))
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>What the charge asks for: its pinned amount (price + any added tax) once attempted, else its shelf price.</summary>
    public async Task<long> AmountDueAsync(UsageCharge charge, CancellationToken ct) =>
        (await RecurringChargePin.PinnedAsync(db, charge.Reference, ct))?.ChargeMinor ?? charge.PriceMinor;

    /// <summary>
    /// The customer's own attempt from the storefront "complete payment" page (<c>usage_charge_pay_page</c>): charge a past-due
    /// (or abandoned — the usage was consumed and the money is owed) usage charge now, ON-SESSION, so the bank may ask for
    /// 3-D Secure; optionally on another of the customer's saved cards. A fresh attempt key, the reference's pinned amount;
    /// a decline sends no email (the customer sees it on the page). Settling it posts once and publishes
    /// <see cref="UsageChargeSettled"/>, so Usage re-grants a taken-back credit and lifts the balance's hold. Returns null
    /// when the charge is not the customer's.
    /// </summary>
    public async Task<UsageChargePayResult?> PayAsync(
        Guid tenantId, string email, Guid userId, string reference, Guid? savedPaymentMethodId, CancellationToken ct,
        MockScenario? scenario = null)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var charge = await db.UsageCharges
            .SingleOrDefaultAsync(c => c.Reference == reference && c.TenantId == tenantId && c.CustomerEmail == normalized, ct);
        if (charge is null)
        {
            return null;
        }

        if (charge.Status is not (UsageChargeStatus.PastDue or UsageChargeStatus.Abandoned))
        {
            return new UsageChargePayResult(charge, UsageChargePayOutcome.NotPayable, null, null);
        }

        DefaultSavedCard? chosen = null;
        if (savedPaymentMethodId is { } methodId)
        {
            chosen = await DefaultSavedCard.FindOwnedAsync(db, tenantId, userId, methodId, ct);
            if (chosen is null)
            {
                return new UsageChargePayResult(charge, UsageChargePayOutcome.UnknownPaymentMethod, null, null);
            }
        }

        var response = await AttemptAsync(charge, UsageChargeTrigger.Customer, finalRetry: false, ct, chosen, scenario);
        await db.SaveChangesAsync(ct);
        var outcome = response?.Outcome switch
        {
            PaymentOutcome.Succeeded => UsageChargePayOutcome.Paid,
            PaymentOutcome.RequiresAction => UsageChargePayOutcome.RequiresAction,
            null => UsageChargePayOutcome.ProviderUnavailable,
            _ => UsageChargePayOutcome.Declined,
        };
        return new UsageChargePayResult(
            charge, outcome, response?.PaymentIntentId, outcome == UsageChargePayOutcome.RequiresAction ? response?.ClientSecret : null);
    }

    /// <summary>
    /// One attempt: pin → attempt row (committed before the provider call) → the provider → settle or dun. An attempt the
    /// provider never answered (it threw) duns silently (reason <c>Error</c>, no event — no customer-visible failure) and
    /// keeps its key for the next try. Recording a SETTLED charge happens outside the catch, so a failure to record money
    /// that moved aborts (and is retried under the same key) instead of dunning a customer who paid.
    /// </summary>
    private async Task<PaymentResponse?> AttemptAsync(
        UsageCharge charge, UsageChargeTrigger trigger, bool finalRetry, CancellationToken ct, DefaultSavedCard? chosenCard = null,
        MockScenario? scenario = null)
    {
        var now = time.GetUtcNow();
        RecurringChargeTaxResult tax;
        UsageChargeAttempt attempt;
        PaymentResponse response;
        try
        {
            var accounts = await AccountsAsync(charge.StorefrontId, ct);
            // Computed once per reference and PINNED (persisted before the provider call): every attempt — a retry after a
            // failure, a redelivery, a rate change in between — charges the same amount.
            tax = await RecurringChargePin.PinAsync(db, time, charge.Reference, () => ComputeTax(charge, accounts), ct);
            attempt = await BeginAttemptAsync(charge, trigger, tax, now, ct, chosenCard);

            // The customer's default saved card, MERCHANT-INITIATED (off-session: CustomerPresent stays false), exactly as a
            // renewal charges its stored instrument (pay_disp_5). No card (an overage only) → the host account, as before.
            // The customer's own attempt on the "complete payment" page is ON-SESSION (usage_charge_pay_page): the bank may
            // ask for 3-D Secure, and the customer is there to answer it.
            var account = modeResolver.DefaultAccountForHost();
            response = await registry.Resolve(account).AuthorizeAsync(
                new PaymentRequest(
                    Guid.Empty, tax.ChargeMinor, charge.Currency, attempt.IdempotencyKey, PaymentMethodKind.Card, account,
                    charge.ProviderCustomerId, charge.ProviderPaymentMethodId,
                    Scenario: scenario, CustomerPresent: trigger == UsageChargeTrigger.Customer),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Usage charge {Reference} could not be charged; marked past-due and retried on schedule", charge.Reference);
            charge.MarkPastDue(now, SubscriptionChargeOutcomes.Error);
            return null;
        }

        attempt.PaymentIntentId = response.PaymentIntentId;
        attempt.Outcome = response.Outcome.ToString();
        charge.AttemptAnswered(now);
        if (response.Outcome != PaymentOutcome.Succeeded)
        {
            await DunAsync(charge, attempt, response, tax, finalRetry, now, ct, announce: trigger != UsageChargeTrigger.Customer);
            return response;
        }

        await SettleAsync(charge, attempt, tax, response, ct);
        return response;
    }

    /// <summary>The attempt this charge is made under, COMMITTED before the provider is asked: the last one again when the
    /// provider never answered it (same key), else a new one with a fresh key.</summary>
    private async Task<UsageChargeAttempt> BeginAttemptAsync(
        UsageCharge charge, UsageChargeTrigger trigger, RecurringChargeTaxResult tax, DateTimeOffset now, CancellationToken ct,
        DefaultSavedCard? chosenCard = null)
    {
        var last = await db.UsageChargeAttempts
            .Where(a => a.UsageChargeId == charge.Id)
            .OrderByDescending(a => a.Attempt)
            .FirstOrDefaultAsync(ct);
        if (last is { Outcome: SubscriptionChargeOutcomes.Pending })
        {
            return last; // same key → the same card it was sent with (a provider rejects a reused key with other parameters)
        }

        // A retry under a NEW key charges the card that is the customer's default NOW (they may have replaced the card that
        // declined); with none left it keeps the card the charge was last made on.
        // A card the customer chose on the "complete payment" page is used for this attempt (and stays the charge's card
        // until a later retry finds another default).
        var card = chosenCard
            ?? (charge.AttemptCount > 0 ? await DefaultSavedCard.FindAsync(db, charge.TenantId, charge.CustomerEmail, ct) : null);
        if (card is not null)
        {
            charge.UseInstrument(card.ProviderCustomerId, card.ProviderPaymentMethodId, now);
        }

        var attempt = new UsageChargeAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = charge.TenantId,
            UsageChargeId = charge.Id,
            Attempt = charge.AttemptCount,
            IdempotencyKey = charge.NextAttemptKey,
            Trigger = trigger,
            AmountMinor = tax.ChargeMinor,
            Currency = charge.Currency,
            Outcome = SubscriptionChargeOutcomes.Pending,
            CreatedAt = StoredTime.Of(now),
        };
        charge.KeyIssued(now);
        db.UsageChargeAttempts.Add(attempt);
        await db.SaveChangesAsync(ct);
        return attempt;
    }

    /// <summary>
    /// The provider answered without settling: past due (the first failure starts the schedule), nothing posted, and Usage
    /// + the customer are told (<see cref="UsageChargeFailed"/>, bus outbox). The final scheduled retry not settling
    /// abandons the charge.
    /// </summary>
    private async Task DunAsync(
        UsageCharge charge, UsageChargeAttempt attempt, PaymentResponse response, RecurringChargeTaxResult tax, bool finalRetry,
        DateTimeOffset now, CancellationToken ct, bool announce = true)
    {
        charge.MarkPastDue(now, response.Outcome.ToString());
        if (finalRetry)
        {
            charge.Abandon(now);
        }

        logger.LogWarning(
            "Usage charge {Reference} for storefront {StorefrontId} was not settled ({Outcome}, {ErrorCode}, attempt {Attempt}); nothing posted, {State}",
            charge.Reference, charge.StorefrontId, response.Outcome, response.Error?.Code, attempt.Attempt,
            finalRetry ? "abandoned after its final retry" : $"retried at {charge.NextRetryAt:O}");

        if (!announce)
        {
            return; // the customer's own attempt: they see the answer on the page — no email; Usage already holds the balance
        }

        await publisher.Publish(new UsageChargeFailed(
            charge.TenantId, charge.StorefrontId, charge.CustomerEmail, charge.Kind, charge.Meter, charge.Quantity, charge.Reference,
            tax.ChargeMinor, charge.Currency, FailureReason(response.Outcome), attempt.Attempt, StoredTime.Of(now),
            charge.NextRetryAt, charge.AbandonsAfter, finalRetry), ct);
    }

    /// <summary>
    /// An auto top-up the customer has no default card for (owner decision 2026-11-06): recorded as Skipped — no pin, no
    /// attempt, no provider call, no posting, no dunning — and <see cref="UsageAutoLoadSkipped"/> published in the same
    /// SaveChanges (bus outbox): Usage takes back the credit and pauses auto-load until a card is ready, Notifications asks
    /// the customer to add one.
    /// </summary>
    private async Task SkipAsync(UsageCharge charge, DateTimeOffset now, CancellationToken ct)
    {
        charge.Skip(now);
        logger.LogWarning(
            "Usage auto-load {Reference} for storefront {StorefrontId} skipped: the customer has no default saved card; nothing charged",
            charge.Reference, charge.StorefrontId);
        await publisher.Publish(new UsageAutoLoadSkipped(
            charge.TenantId, charge.StorefrontId, charge.CustomerEmail, charge.Meter, charge.Quantity, charge.Reference, charge.PriceMinor,
            charge.Currency, UsageAutoLoadSkipReason.NoSavedCard, StoredTime.Of(now)), ct);
        await db.SaveChangesAsync(ct);
    }

    private static ChargeFailureReason FailureReason(PaymentOutcome outcome) => outcome switch
    {
        PaymentOutcome.RequiresAction => ChargeFailureReason.RequiresAction,
        PaymentOutcome.Cancelled => ChargeFailureReason.Cancelled,
        _ => ChargeFailureReason.Failed,
    };

    private RecurringChargeTaxResult ComputeTax(UsageCharge charge, StorefrontLedgerAccounts? accounts)
    {
        var taxInclusive = accounts?.TaxInclusive ?? false;
        var computed = RecurringChargeTax.For(charge.PriceMinor, accounts?.TaxRateBasisPoints, taxInclusive);
        SubscriptionService.LogUnknownRate(logger, computed, taxInclusive, charge.Reference, charge.StorefrontId);
        return computed;
    }

    private async Task<StorefrontLedgerAccounts?> AccountsAsync(Guid? storefrontId, CancellationToken ct) =>
        storefrontId is { } sid
            ? await db.StorefrontLedgerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.StorefrontId == sid, ct)
            : null;

    /// <summary>
    /// The charge settled: mark it, announce it (<see cref="UsageChargeSettled"/> with the P1-shaped tax facts of exactly
    /// the split posted, ADR-0063 P4b) and post the sale — one SaveChanges, so the event exists iff the entry does. A
    /// reference that is somehow posted already is marked settled without a second entry or event.
    /// </summary>
    private async Task SettleAsync(
        UsageCharge charge, UsageChargeAttempt attempt, RecurringChargeTaxResult tax, PaymentResponse response, CancellationToken ct)
    {
        var storefrontId = charge.StorefrontId;
        var currency = charge.Currency;
        var reference = charge.Reference;
        var description = charge.Description;
        var accounts = await AccountsAsync(storefrontId, ct);
        var account = modeResolver.DefaultAccountForHost();
        var now = time.GetUtcNow();
        charge.Settle(now);
        attempt.SettledAt = StoredTime.Of(now);
        if (await db.JournalEntries.AnyAsync(e => e.Reference == reference, ct))
        {
            return; // already posted (and announced) for this reference
        }

        var facts = SettledChargeTax.For(tax, description, charge.Quantity, exempt: false, accounts?.TaxInclusive ?? false, accounts?.TaxRateBasisPoints);
        await publisher.Publish(new UsageChargeSettled(
            charge.TenantId, storefrontId, charge.CustomerEmail, charge.Kind, charge.Meter, charge.Quantity, charge.UnitPriceMinor,
            reference, currency, facts.NetMinor, facts.TaxMinor, facts.GrossMinor, facts.TaxInclusive, facts.Scheme, [facts.Line],
            StoredTime.Of(now), attempt.Attempt, response.PaymentIntentId), ct);

        var sale = Ledger.Sale(
            Guid.Empty, tax.ChargeMinor, tax.TaxMinor, 0, currency, time.GetUtcNow(),
            PaymentMethodKind.Card, account.Provider, accounts?.RevenueAccountCode, accounts?.TaxAccountCode, accounts?.ReceivableAccountCode,
            0, accounts?.ShippingAccountCode, storefrontId, reference, description);
        if (sale.Lines.Count > 0)
        {
            db.JournalEntries.Add(sale);
            // renewal_usage_refund_path: the settled usage charge is a Payment of its own (kind UsageCharge, no order,
            // keyed by this reference, carrying its intent id and the tax this entry booked), so the refund path, partial
            // refunds and the dispute webhooks reach it. Committed with the entry, or not at all.
            db.Payments.Add(Payment.ForSettledCharge(
                PaymentKind.UsageCharge, charge.TenantId, sale, accounts?.TaxAccountCode, Guid.Empty, null, response.PaymentIntentId,
                tax.ChargeMinor, currency, account.Provider, storefrontId, null, null, time.GetUtcNow()));
            await db.SaveChangesAsync(ct);
        }
    }
}
