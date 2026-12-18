using System.Data;
using System.Text.Json;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Fulfillment.Domain;

namespace ThreeCommerce.Fulfillment.Infrastructure;

/// <summary>
/// Order holds before fulfilment (mt4_9). Evaluates automatic holds (a stock shortfall, ADR-0078),
/// captures held orders so they can fulfil on release, and lets operators place/release holds.
/// </summary>
public sealed class OrderHoldService(
    FulfillmentDbContext db, TimeProvider clock, ReservationService reservations,
    FulfilmentProcessor processor, IPublishEndpoint publisher, ILogger<OrderHoldService> logger)
{
    public Task<bool> HasActiveHoldAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        db.OrderHolds.AnyAsync(h => h.TenantId == tenantId && h.OrderId == orderId && h.Status == HoldStatus.Active, ct);

    public Task<bool> HeldOrderExistsAsync(Guid orderId, CancellationToken ct) =>
        db.HeldOrders.AnyAsync(h => h.OrderId == orderId, ct);

    public async Task<OrderHold> PlaceHoldAsync(
        Guid tenantId, Guid orderId, HoldReason reason, string? note, string? placedBy, CancellationToken ct,
        Func<OrderHold, CancellationToken, Task>? staged = null)
    {
        var hold = OrderHold.Place(tenantId, orderId, reason, note, placedBy, clock.GetUtcNow());
        db.OrderHolds.Add(hold);
        if (staged is not null)
        {
            await staged(hold, ct); // the admin audit commits in this SaveChanges (ADR-0097)
        }

        await db.SaveChangesAsync(ct);
        return hold;
    }

    public Task<List<OrderHold>> ListAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        db.OrderHolds.AsNoTracking()
            .Where(h => h.TenantId == tenantId && h.OrderId == orderId)
            .OrderByDescending(h => h.CreatedAt)
            .ToListAsync(ct);

    /// <summary>
    /// A paid order's stock (ADR-0078): make its hold cover every warehouse line (<see cref="ReservationService.AllocateAsync"/>
    /// — the checkout hold, topped up from sellable stock when it lapsed or stock was corrected below it). If stock still
    /// cannot cover the order, place an Inventory hold, publish <see cref="OrderStockShortfall"/> and count it: the order
    /// is never shipped short (it used to confirm whatever was on hand and drop the rest). Returns the hold placed, or null.
    /// An order already on an active Inventory hold is left as it is (idempotent on redelivery).
    /// </summary>
    public async Task<OrderHold?> EvaluateInventoryHoldAsync(OrderConfirmed m, CancellationToken ct)
    {
        var alreadyHeld = await db.OrderHolds.AnyAsync(
            h => h.OrderId == m.OrderId && h.Reason == HoldReason.Inventory && h.Status == HoldStatus.Active, ct);
        if (alreadyHeld)
        {
            return null;
        }

        var warehouseLines = FulfilmentProcessor.WarehouseLines(m);
        if (warehouseLines.Count == 0)
        {
            return null;
        }

        var shortages = await reservations.AllocateAsync(m.TenantId, m.OrderId, warehouseLines, ct);
        if (shortages.Count == 0)
        {
            return null;
        }

        var note = "Insufficient stock: " + string.Join("; ", shortages.Select(s =>
            $"product {s.ProductId}{(s.VariantId is { } v ? $" variant {v}" : "")} needs {s.Requested}, {s.Available} held"));
        var hold = await PlaceHoldAsync(m.TenantId, m.OrderId, HoldReason.Inventory,
            note.Length <= 1000 ? note : note[..1000], "system", ct);
        await publisher.Publish(new OrderStockShortfall(
            m.OrderId, m.TenantId, hold.Id,
            shortages.Select(s => new StockShortage(s.ProductId, s.VariantId, s.Requested, s.Available)).ToList(),
            clock.GetUtcNow()), ct);
        await db.SaveChangesAsync(ct); // the outboxed event
        StockReservationMetrics.Shortfall();
        logger.LogWarning(
            "Order {OrderId} is short of stock on {LineCount} warehouse line(s); placed Inventory hold {HoldId} instead of fulfilling: {Shortages}",
            m.OrderId, shortages.Count, hold.Id, note);
        return hold;
    }

    /// <summary>Store a held order's payload so it can fulfil once all holds clear (mt4_9).</summary>
    public async Task CaptureHeldOrderAsync(OrderConfirmed m, CancellationToken ct)
    {
        db.HeldOrders.Add(new HeldOrder
        {
            Id = Guid.CreateVersion7(),
            TenantId = m.TenantId,
            OrderId = m.OrderId,
            PayloadJson = JsonSerializer.Serialize(m),
            CreatedAt = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Release a hold; if it was the last active one, fulfil the captured order.</summary>
    public async Task<OrderHold?> ReleaseHoldAsync(
        Guid tenantId, Guid holdId, CancellationToken ct, Func<OrderHold, CancellationToken, Task>? staged = null)
    {
        var hold = await db.OrderHolds.SingleOrDefaultAsync(h => h.Id == holdId && h.TenantId == tenantId, ct);
        if (hold is null)
        {
            return null;
        }

        if (hold.IsActive)
        {
            hold.Release(clock.GetUtcNow());
            if (staged is not null)
            {
                await staged(hold, ct); // the admin audit commits in this SaveChanges (ADR-0097)
            }

            await db.SaveChangesAsync(ct);
        }

        if (!await HasActiveHoldAsync(tenantId, hold.OrderId, ct))
        {
            await FulfilCapturedAsync(hold.OrderId, ct);
        }

        return hold;
    }

    /// <summary>
    /// Fulfil a captured order once its last hold is released — but only if stock covers it now (ADR-0078): a release
    /// while stock is still short places a fresh Inventory hold and keeps the order captured. Stock moves under
    /// REPEATABLE READ (as in the consumers), so a concurrent hold for the same item fails and nothing is double-held.
    /// </summary>
    private async Task FulfilCapturedAsync(Guid orderId, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            : null;
        var held = await db.HeldOrders.SingleOrDefaultAsync(h => h.OrderId == orderId && !h.Fulfilled, ct);
        if (held is null)
        {
            return;
        }

        var order = JsonSerializer.Deserialize<OrderConfirmed>(held.PayloadJson);
        if (order is not null)
        {
            if (await EvaluateInventoryHoldAsync(order, ct) is not null)
            {
                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }

                return; // still short: held again, stays captured
            }

            await processor.FulfilAsync(order, publisher, ct);
        }

        held.MarkFulfilled();
        await db.SaveChangesAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
    }
}
