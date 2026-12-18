using System.Globalization;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Reference;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Infrastructure.Consumers;

/// <summary>
/// Applies the saga's terminal decision to the Order aggregate and, on success, publishes
/// the rich OrderConfirmed (with line items) — sourced from the aggregate, so downstream
/// services (Fulfillment, Notifications) never query Ordering directly (ADR-0008).
/// </summary>
public sealed class OrderStatusConsumer(
    OrderingDbContext db, IAuditRecorder audit, PromotionRedemptionService redemptions, OrderNumberAllocator orderNumbers,
    ILogger<OrderStatusConsumer> logger) :
    IConsumer<CheckoutCompleted>, IConsumer<OrderCancelled>, IConsumer<RefundCompleted>, IConsumer<PaymentDisputed>, IConsumer<PaymentChargedBack>,
    IConsumer<GuestOrderOwnerVerified>
{
    /// <summary>How many orders the endpoint updates in parallel (one partition each).</summary>
    public const int Partitions = 16;

    /// <summary>
    /// Applies an order's events one at a time, in queue order, while different orders still run in parallel.
    /// Wire it with <c>.Endpoint(e => e.AddConfigureEndpointCallback(PartitionByOrder))</c>.
    /// <para>
    /// Every event this consumer handles updates the same <c>ordering."Orders"</c> row, and several arrive together:
    /// a dispute that goes straight to lost publishes <see cref="PaymentDisputed"/> and <see cref="PaymentChargedBack"/>
    /// back to back, and refunds follow each other. Consumed in parallel, each ran in the EF outbox's REPEATABLE READ
    /// transaction, whose snapshot is taken at the inbox lock, so every update but the first failed with 40001 until a
    /// retry rescued it, and a retried event could land after a later one (a partial refund retried after the full
    /// refund is skipped, losing <see cref="Order.PartiallyRefunded"/>).
    /// </para>
    /// <para>
    /// ONE partitioner is shared by all six message types, so two different events of one order never overlap
    /// either. That includes <see cref="GuestOrderOwnerVerified"/>: the EmailVerified sweep
    /// (<see cref="GuestOrderAttachConsumer"/>) used to update the matching guest orders itself, outside this
    /// partition, and collided with their status events the same way; it now publishes one of these per order.
    /// The partitioner sits on the endpoint's message pipe, OUTSIDE the per-consumer outbox filter, so the next
    /// event's transaction only opens after the previous one has committed. It is per process: replicas competing on the
    /// queue can still collide, and the retry policy covers that rarer case.
    /// </para>
    /// </summary>
    public static void PartitionByOrder(IReceiveEndpointConfigurator endpoint)
    {
        var partitioner = endpoint.CreatePartitioner(Partitions);
        endpoint.UsePartitioner<CheckoutCompleted>(partitioner, m => m.Message.OrderId);
        endpoint.UsePartitioner<OrderCancelled>(partitioner, m => m.Message.OrderId);
        endpoint.UsePartitioner<RefundCompleted>(partitioner, m => m.Message.OrderId);
        endpoint.UsePartitioner<PaymentDisputed>(partitioner, m => m.Message.OrderId);
        endpoint.UsePartitioner<PaymentChargedBack>(partitioner, m => m.Message.OrderId);
        endpoint.UsePartitioner<GuestOrderOwnerVerified>(partitioner, m => m.Message.OrderId);
    }

    /// <summary>
    /// FR-7: the guest order's email was verified, so the order joins that account's history. Only fills a
    /// missing owner (never overwrites an authenticated checkout's or an earlier attach's UserId). Idempotent.
    /// An order that has not materialized yet is skipped: it attaches at creation from the
    /// <see cref="VerifiedCustomerCopy"/> the sweep recorded (<see cref="AttachVerifiedOwnerAsync"/>).
    /// </summary>
    public async Task Consume(ConsumeContext<GuestOrderOwnerVerified> context)
    {
        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == context.Message.OrderId, context.CancellationToken);
        if (order is null || order.UserId is not null)
        {
            return; // idempotent
        }

        order.UserId = context.Message.UserId;
        await db.SaveChangesAsync(context.CancellationToken);
    }

    /// <summary>
    /// A chargeback opened against the order's payment (phase 2): flag it Disputed so the admin and the
    /// shopper see the state. The order stays in its current status (the money already moved via the
    /// ledger reversal); this is a badge, like <see cref="Order.PartiallyRefunded"/>. Idempotent.
    /// </summary>
    public async Task Consume(ConsumeContext<PaymentDisputed> context)
    {
        if (context.Message.ChargeReference is { Length: > 0 })
        {
            return; // a renewal / usage charge's dispute, not the order's payment (renewal_usage_refund_path)
        }

        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == context.Message.OrderId, context.CancellationToken);
        if (order is null || order.Disputed)
        {
            return; // idempotent
        }

        order.Disputed = true;
        await db.SaveChangesAsync(context.CancellationToken);
    }

    /// <summary>
    /// The dispute closed as lost — the terminal chargeback outcome. Ensure the order carries the Disputed
    /// badge even if the earlier <see cref="PaymentDisputed"/> was never seen (a dispute can open and lose
    /// in a single delivery window). Idempotent; the money already moved via the ledger reversal.
    /// </summary>
    public async Task Consume(ConsumeContext<PaymentChargedBack> context)
    {
        if (context.Message.ChargeReference is { Length: > 0 })
        {
            return; // a renewal / usage charge's chargeback, not the order's payment (renewal_usage_refund_path)
        }

        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == context.Message.OrderId, context.CancellationToken);
        if (order is null || order.Disputed)
        {
            return; // idempotent
        }

        order.Disputed = true;
        await db.SaveChangesAsync(context.CancellationToken);
    }

    /// <summary>
    /// A fully-refunded order moves Confirmed/Delivered → Refunded so the admin order list stops offering
    /// "Refund" and shows the true state. Partial refunds leave the order's status (the money moved
    /// but the order still stands). Idempotent: only a Confirmed or Delivered order transitions.
    /// </summary>
    public async Task Consume(ConsumeContext<RefundCompleted> context)
    {
        if (context.Message.ChargeReference is { Length: > 0 })
        {
            // A renewal / usage charge was refunded (renewal_usage_refund_path): the order's own payment still stands,
            // so the order is neither Refunded nor partially refunded by it.
            return;
        }

        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == context.Message.OrderId, context.CancellationToken);
        // Confirmed, or Delivered (an RMA is mostly raised after delivery — audit money F22). There is no Shipped
        // status on the order. A Refunded/Cancelled/Pending order is left alone (idempotent).
        if (order is null || order.Status is not (OrderStatus.Confirmed or OrderStatus.Delivered))
        {
            return;
        }

        if (context.Message.FullyRefunded)
        {
            order.Status = OrderStatus.Refunded;
        }
        else
        {
            // Partial refund: the order still stands (stays Confirmed) but is flagged so the admin can
            // tell it apart — this is why "RefundIssued RMAs" can exceed "Refunded orders". Idempotent.
            order.PartiallyRefunded = true;
        }

        await db.SaveChangesAsync(context.CancellationToken);
    }

    public async Task Consume(ConsumeContext<CheckoutCompleted> context)
    {
        var order = await db.Orders.Include(o => o.Lines)
            .SingleOrDefaultAsync(o => o.Id == context.Message.OrderId, context.CancellationToken);
        if (order is not null)
        {
            if (order.Status is not (OrderStatus.Pending or OrderStatus.AwaitingPayment))
            {
                return; // idempotent: already confirmed/cancelled
            }

            order.Status = OrderStatus.Confirmed;
            await AttachVerifiedOwnerAsync(order, context.CancellationToken);
            await db.SaveChangesAsync(context.CancellationToken);
        }
        else
        {
            var attempt = await db.CheckoutAttempts.Include(a => a.Lines)
                .SingleOrDefaultAsync(a => a.Id == context.Message.OrderId, context.CancellationToken);
            if (attempt is null || attempt.Status != CheckoutAttemptStatus.AwaitingPayment)
            {
                return;
            }

            // Allocated and committed OUTSIDE this REPEATABLE READ transaction (see OrderNumberAllocator): the
            // counter row is shared by every order of the storefront, so a read-then-increment here collided
            // (40001/23505) whenever two orders of one storefront confirmed together. A rollback below burns
            // the number — gaps are accepted; uniqueness is the (StorefrontId, PublicOrderNumber) index.
            var orderNumber = await orderNumbers.NextAsync(attempt.StorefrontId, context.CancellationToken);
            order = attempt.ToOrder(orderNumber, DateTimeOffset.UtcNow);
            attempt.Status = CheckoutAttemptStatus.Confirmed;
            await AttachVerifiedOwnerAsync(order, context.CancellationToken);
            db.Orders.Add(order);

            // ADR-0063 P1b: an intra-EU distance sale counts toward its seller's EUR 10,000 threshold from the moment
            // it is confirmed — in THIS transaction, so the running total can neither miss a confirmed sale nor count
            // one that rolled back, and keyed by (order, destination), so a redelivery cannot count it twice. A sale whose
            // lines go to different Member States records one row per destination (ADR-0063 § 16).
            var distanceSales = EuDistanceSale.For(order, attempt.CreatedAt, DateTimeOffset.UtcNow);
            db.EuDistanceSales.AddRange(distanceSales);

            await db.SaveChangesAsync(context.CancellationToken);

            // ADR-0063 § 16, OSS threshold crossing: each row travels (bus outbox, this transaction) so Payments' copy of the
            // running total can re-decide a renewal's scheme once the seller crosses the threshold.
            foreach (var sale in distanceSales)
            {
                await context.Publish(EuDistanceSaleEvents.Recorded(sale));
            }
        }

        // CONFIRM the coupon redemption (ADR-0052): the hold taken at checkout is now spent for good.
        // Status-guarded inside the service, so a redelivered CheckoutCompleted confirms nothing twice —
        // and the early returns above already make this whole path idempotent.
        await redemptions.ConfirmAsync(order.Id, DateTimeOffset.UtcNow, context.CancellationToken);

        // A purchase is timeline-worthy activity (mt6_1): without this, the Mission Control
        // "Activity timeline" only ever shows admin mutations and confirmed orders are invisible.
        // Recorded here — the single place an order becomes Confirmed — and delivered through the
        // same consumer outbox as OrderConfirmed below, so it lands iff the confirmation does.
        // Guarded by the idempotency checks above: a redelivered CheckoutCompleted returns early.
        await audit.RecordAsync(PurchaseAudit(order), context.CancellationToken);

        // The rich event, built by the one mapping the operator backfill reuses (ADR-0060) — the per-line
        // refund basis (rma_disc) included. Never inline it here again: a backfilled event must equal this one.
        await context.Publish(OrderConfirmedFactory.From(order));

        // COGS accrual (phase 1): wires the previously-dormant SupplierPayable path. Each line carries the
        // unit cost of the offer that SUPPLIED it (snapshotted at checkout with its SupplierId, ADR-0059), so
        // the supplier and the accrued cost are one offer. Payments turns the event into per-store accruals.
        await PublishOrderCostsAsync(order, context);

        // Recurring lines set up a subscription in Payments (mt7_3); the first period was paid with the order.
        var recurringLines = order.Lines.Where(l => l.BillingMode == BillingMode.Recurring && l.BillingPeriod != BillingPeriod.Once).ToList();
        if (recurringLines.Count == 0)
        {
            return;
        }

        var (taxInclusive, exemptProductIds) = await SubscriptionTaxTermsAsync(order, recurringLines, context.CancellationToken);
        foreach (var line in recurringLines)
        {
            await context.Publish(SubscriptionRequestFor(order, line, taxInclusive, exemptProductIds.Contains(line.ProductId)));
        }
    }

    /// <summary>
    /// The subscription a recurring line sets up. Its price is the RENEWAL price, which is not always what the first
    /// period cost (ADR-0057): the first period was paid with the order at the fully discounted price; a renewal keeps
    /// only the discount of promotions flagged AppliesToRenewals (an introductory promotion and the storefront-wide
    /// percentage drop off, so renewals go back to list). It is the WHOLE line — unit × quantity less the line's
    /// renewal discount (<see cref="OrderLine.RenewalPriceMinor"/>, owner decision 2026-10-27) — matching the cart's
    /// "renews at" preview and the first charge; before that decision it was one unit's price whatever the quantity.
    /// </summary>
    public static SubscriptionRequested SubscriptionRequestFor(Order order, OrderLine line, bool? taxInclusive, bool taxExempt)
    {
        // The LINE's scheme and place of supply (ADR-0063 § 16, OSS renewals, owner decision 2026-11-06): an OSS line
        // renews at its destination's rate. Ordering's enum crosses by numeric value (pinned by SettledChargeContractTests).
        var (scheme, destination) = order.LineTaxTerms(line);
        // A line zero-rated as an export at purchase renews zero-rated (renewal tax follows the regime the line was sold
        // under: shown == charged, ADR-0057/0063).
        var exempt = taxExempt || scheme == TaxScheme.Export;
        return new(order.TenantId, order.Id, order.Email, line.ProductId, line.VariantId, line.BillingPeriod, line.RenewalPriceMinor(), order.Currency,
            order.StorefrontId, taxInclusive, exempt, line.Quantity,
            (BuildingBlocks.Contracts.Tax.Facts.TaxScheme)(int)scheme, destination.Length == 0 ? null : destination);
    }

    /// <summary>
    /// The tax TERMS a subscription line was sold under (ADR-0063 §7.1 / P4), snapshotted for its renewals:
    /// the storefront's regime (does the price contain the tax?) and which lines were destination-exempt for
    /// the order's ship-to — the same <see cref="ProductCopy.RuleFor"/> lookup checkout used to drop a line from
    /// the tax base. The rate is NOT snapshotted: Payments applies the rate in force at each renewal. A store with
    /// no projected config reports null (checkout charged no tax; Payments falls back to its own projection).
    /// </summary>
    private async Task<(bool? TaxInclusive, HashSet<Guid> ExemptProductIds)> SubscriptionTaxTermsAsync(
        Order order, List<OrderLine> lines, CancellationToken ct)
    {
        bool? inclusive = order.StorefrontId is { } sid
            ? (await db.StorefrontTaxCopies.AsNoTracking().SingleOrDefaultAsync(c => c.StorefrontId == sid, ct))?.TaxInclusive
            : null;
        var productIds = lines.Select(l => l.ProductId).Distinct().ToList();
        // Entities, not a .Select of ShipRules: the jsonb converter only runs on materialization (see checkout).
        var copies = await db.ProductCopies.AsNoTracking().Where(p => productIds.Contains(p.ProductId)).ToListAsync(ct);
        var shipTo = order.ShipCountry.Trim().ToUpperInvariant();
        var exempt = copies.Where(c => c.RuleFor(shipTo) is { ChargeDestinationTax: false }).Select(c => c.ProductId).ToHashSet();
        return (inclusive, exempt);
    }

    /// <summary>
    /// Aggregates per-supplier gross cost of goods over the order's lines and publishes
    /// <see cref="OrderCostsRecognized"/> for Payments to accrue. A line's cost is the
    /// <see cref="OrderLine.SupplierUnitCostMinor"/> snapshotted at checkout from the SAME offer that set its
    /// <see cref="OrderLine.SupplierId"/> and its price (<c>OfferResolution.ResolveLineOffer</c>: this storefront,
    /// the order's currency, an approved supplier — ADR-0059) × quantity. Offers are NOT re-resolved here, so
    /// the cost can never come from a different offer (another store, another currency, another supplier) than
    /// the one the line was sold with, and it is always in the order's currency — no FX relabel is needed.
    /// <para>
    /// Approval-gated COGS (DECISION A): a supplier suspended between checkout and confirmation accrues
    /// nothing for its lines. What WAS accrued is recorded per line in <see cref="OrderLine.BookedSupplierCostMinor"/>
    /// (same unit of work as the publish), and every reversal values returned goods from that figure. A
    /// supplier line with zero cost is logged, so a silent non-accrual is distinguishable from "no supplier
    /// lines". Nothing is published when the total is zero.
    /// </para>
    /// </summary>
    private async Task PublishOrderCostsAsync(Order order, ConsumeContext context)
    {
        var supplierLines = order.Lines.Where(l => l.SupplierId is { } sid && sid != Guid.Empty).ToList();
        if (supplierLines.Count == 0)
        {
            return;
        }

        var lineSupplierIds = supplierLines.Select(l => l.SupplierId!.Value).Distinct().ToList();
        var approvedSupplierIds = (await db.SupplierApprovalCopies.AsNoTracking()
            .Where(s => s.Approved && lineSupplierIds.Contains(s.SupplierId))
            .Select(s => s.SupplierId)
            .ToListAsync(context.CancellationToken)).ToHashSet();

        var perSupplier = new Dictionary<Guid, long>();
        foreach (var line in supplierLines)
        {
            var supplierId = line.SupplierId!.Value;
            if (!approvedSupplierIds.Contains(supplierId))
            {
                logger.LogWarning(
                    "OrderCostsRecognized: order {OrderId} product {ProductId} supplier {SupplierId} is no longer approved; no COGS accrued for this line",
                    order.Id, line.ProductId, supplierId);
                continue;
            }

            var lineCost = line.SupplierUnitCostMinor * line.Quantity;
            if (lineCost <= 0)
            {
                logger.LogWarning(
                    "OrderCostsRecognized: order {OrderId} product {ProductId} resolved supplier {SupplierId} but zero supplier cost; no COGS accrued for this line",
                    order.Id, line.ProductId, supplierId);
                continue;
            }

            line.BookedSupplierCostMinor = lineCost;
            perSupplier[supplierId] = perSupplier.GetValueOrDefault(supplierId) + lineCost;
        }

        if (perSupplier.Count == 0)
        {
            return;
        }

        // Record what is booked in the same unit of work as the publish (consumer outbox): the accrual and
        // the figure its reversals read can never disagree.
        await db.SaveChangesAsync(context.CancellationToken);

        var items = perSupplier.Select(kv => new SupplierCostItem(kv.Key, kv.Value)).ToList();
        await context.Publish(
            new OrderCostsRecognized(order.Id, order.StorefrontId, order.TenantId, order.Currency, items),
            context.CancellationToken);
    }

    /// <summary>
    /// The audit draft for a confirmed purchase — this is what the Mission Control activity
    /// timeline renders. The actor is the shopper (or "guest" when the order has no owner yet);
    /// the summary carries order number + amount only — the shopper's email is PII and stays out
    /// of the audit store (mt6_2 GOTCHA).
    /// </summary>
    public static AuditDraft PurchaseAudit(Order order) =>
        AuditCategories.Mutation(
            order.TenantId,
            order.UserId,
            order.UserId is null ? "guest" : "customer",
            "Order",
            order.Id.ToString(),
            "ordering.order.confirm",
            string.Create(CultureInfo.InvariantCulture, $"#{order.PublicOrderNumber} {Money.Amount(order.GrossMinor, order.Currency)} {order.Currency}"));

    /// <summary>
    /// FR-7 (both directions): a guest order confirming AFTER the shopper already verified an
    /// account with that email attaches at creation — the EmailVerified sweep in
    /// <see cref="GuestOrderAttachConsumer"/> only catches orders that existed at that moment.
    /// Only ever fills a missing owner; never overwrites an authenticated checkout's UserId,
    /// and only from a VERIFIED email (the copy row is written on EmailVerified alone).
    /// </summary>
    private async Task AttachVerifiedOwnerAsync(Order order, CancellationToken ct)
    {
        if (order.UserId is not null)
        {
            return;
        }

        var email = order.Email.Trim().ToLowerInvariant();
        var verified = await db.VerifiedCustomerCopies.SingleOrDefaultAsync(c => c.Email == email, ct);
        if (verified is not null)
        {
            order.UserId = verified.UserId;
        }
    }

    public async Task Consume(ConsumeContext<OrderCancelled> context)
    {
        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == context.Message.OrderId, context.CancellationToken);
        var attempt = await db.CheckoutAttempts.SingleOrDefaultAsync(a => a.Id == context.Message.OrderId, context.CancellationToken);
        if (order is not null && order.Status is OrderStatus.Pending or OrderStatus.AwaitingPayment)
        {
            order.Status = OrderStatus.Cancelled;
        }

        if (attempt is not null && attempt.Status == CheckoutAttemptStatus.AwaitingPayment)
        {
            attempt.Status = CheckoutAttemptStatus.Cancelled;
        }

        await db.SaveChangesAsync(context.CancellationToken);

        // RELEASE the coupon hold (ADR-0052). This is the single cancellation path the saga funnels
        // AwaitingPayment -> Cancelled through — a failed payment, an explicit cancel and the 30-minute
        // expiry timeout all publish OrderCancelled — so an abandoned checkout never burns a limited code.
        // Status-guarded and idempotent: only a RESERVED redemption is released, a confirmed one stays
        // spent, and a redelivered OrderCancelled gives the count back only once.
        await redemptions.ReleaseAsync(context.Message.OrderId, DateTimeOffset.UtcNow, context.CancellationToken);
    }
}
