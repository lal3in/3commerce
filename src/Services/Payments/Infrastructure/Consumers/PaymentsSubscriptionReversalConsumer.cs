using System.Globalization;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.Payments.Domain;

namespace ThreeCommerce.Payments.Infrastructure.Consumers;

/// <summary>
/// The money for a recurring purchase went back, so the purchase ends (audit E3 / money F21, decision D2, ADR-0096). On a
/// FULL refund (<see cref="RefundCompleted.FullyRefunded"/>) or a lost chargeback (<see cref="PaymentChargedBack"/>):
/// <list type="bullet">
/// <item>of an ORDER's checkout payment with recurring lines — every subscription of the order is cancelled at once (no
/// further renewals; an attempt still waiting for 3-D Secure is cancelled at the provider) and
/// <see cref="EntitlementsRevoked"/> revokes every entitlement of the order;</item>
/// <item>of a RENEWAL's own charge — its subscription is cancelled and only that subscription's product line is revoked.</item>
/// </list>
/// A partial refund changes nothing. A renewal charge for a closed period (<see cref="SubscriptionService.IsClosedPeriodCharge"/>)
/// was refunded precisely because the period was paid otherwise, so its refund ends nothing. Each cancellation is audited as a
/// system mutation (<c>payments.subscription.cancel_reversed</c>) in the same unit of work (bus outbox) as the cancellation
/// and the revocation. Idempotent: a cancelled subscription is not cancelled (or audited) again, and the revocation is
/// idempotent for the Entitlement service. Named for its service (ADR-0060): Ordering and Xero's consumers also take
/// <see cref="RefundCompleted"/> / <see cref="PaymentChargedBack"/>.
/// </summary>
public sealed class PaymentsSubscriptionReversalConsumer(
    PaymentsDbContext db,
    SubscriptionService subscriptions,
    IAuditRecorder audit,
    TimeProvider time,
    ILogger<PaymentsSubscriptionReversalConsumer> logger) : IConsumer<RefundCompleted>, IConsumer<PaymentChargedBack>
{
    /// <summary>The audit action of a subscription cancelled because its money went back.</summary>
    public const string AuditAction = "payments.subscription.cancel_reversed";

    public const string Refunded = "refunded";
    public const string ChargedBack = "charged_back";

    public async Task Consume(ConsumeContext<RefundCompleted> context)
    {
        var m = context.Message;
        if (!m.FullyRefunded)
        {
            return; // a partial refund changes nothing (D2)
        }

        var ct = context.CancellationToken;
        var intent = await db.Refunds.AsNoTracking().Where(r => r.Id == m.RefundId).Select(r => r.PaymentIntentId).SingleOrDefaultAsync(ct);
        var payment = intent is { Length: > 0 }
            ? await db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.PaymentIntentId == intent, ct)
            : await (m.ChargeReference is { Length: > 0 } reference
                    ? db.Payments.AsNoTracking().Where(p => p.ChargeReference == reference)
                    : db.Payments.AsNoTracking().Where(p => p.OrderId == m.OrderId && p.Kind == PaymentKind.Order))
                .SingleOrDefaultAsync(ct);
        await ReverseAsync(context, payment, Refunded, ct);
    }

    public async Task Consume(ConsumeContext<PaymentChargedBack> context)
    {
        var ct = context.CancellationToken;
        var payment = await db.Payments.AsNoTracking()
            .SingleOrDefaultAsync(p => p.PaymentIntentId == context.Message.PaymentIntentId, ct);
        await ReverseAsync(context, payment, ChargedBack, ct);
    }

    private async Task ReverseAsync(ConsumeContext context, Payment? payment, string reason, CancellationToken ct)
    {
        if (payment is null)
        {
            return;
        }

        List<Subscription> affected;
        IReadOnlyList<RevokedEntitlementLine>? lines;
        switch (payment.Kind)
        {
            case PaymentKind.Order:
                affected = await db.Subscriptions
                    .Where(s => s.OrderId == payment.OrderId && s.TenantId == payment.TenantId)
                    .ToListAsync(ct);
                lines = null; // the whole order's access
                break;
            case PaymentKind.Renewal when payment.SubscriptionId is { } subscriptionId && !SubscriptionService.IsClosedPeriodCharge(payment.ChargeReference):
                affected = await db.Subscriptions.Where(s => s.Id == subscriptionId && s.TenantId == payment.TenantId).ToListAsync(ct);
                lines = affected.Select(s => new RevokedEntitlementLine(s.ProductId, s.VariantId)).ToList();
                break;
            default:
                return; // a usage charge, or a closed-period renewal charge: no recurring purchase ends
        }

        if (affected.Count == 0)
        {
            return; // no recurring lines: nothing renews, nothing to revoke here
        }

        foreach (var subscription in affected)
        {
            if (subscription.Status == SubscriptionStatus.Cancelled)
            {
                await subscriptions.CancelAndVoidAsync(subscription, ct); // still voids an attempt left open
                continue;
            }

            await subscriptions.CancelAndVoidAsync(subscription, ct);
            await audit.RecordAsync(
                AuditCategories.Mutation(
                    subscription.TenantId, actorId: null, actorRole: "system", "Subscription", subscription.Id.ToString(), AuditAction,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Cancelled: payment {payment.Id} ({payment.ChargeReference ?? "order " + payment.OrderId}) was {(reason == Refunded ? "fully refunded" : "charged back")}")),
                ct);
            logger.LogWarning(
                "Subscription {SubscriptionId} cancelled: payment {PaymentId} ({Kind}, {ChargeReference}) of order {OrderId} was {Reason}",
                subscription.Id, payment.Id, payment.Kind, payment.ChargeReference, payment.OrderId, reason);
        }

        await context.Publish(new EntitlementsRevoked(payment.TenantId, payment.OrderId, lines, reason, time.GetUtcNow()), ct);
        await db.SaveChangesAsync(ct);
    }
}
