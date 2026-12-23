using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Fulfillment.Domain;

namespace ThreeCommerce.Fulfillment.Infrastructure;

/// <summary>A warehouse line to reserve/confirm: (product, variant, quantity).</summary>
public sealed record ReservationLine(Guid ProductId, Guid? VariantId, int Quantity);

/// <summary>A returned line to restock into a specific location: (product, variant, location, quantity).</summary>
public sealed record RestockLine(Guid ProductId, Guid? VariantId, Guid LocationId, int Quantity);

/// <summary>A line stock cannot cover: <c>Requested</c> units asked, <c>Available</c> units that could be held (ADR-0078).</summary>
public sealed record StockShortfall(Guid ProductId, Guid? VariantId, int Requested, int Available);

/// <summary>What <see cref="ReservationService.ReserveAsync"/> did: held every line, or nothing (with the shortages).</summary>
public sealed record ReserveOutcome(bool Reserved, IReadOnlyList<StockShortfall> Shortages)
{
    public static readonly ReserveOutcome Held = new(true, []);
}

/// <summary>
/// Warehouse stock holds per order (ADR-0078; mt4_2 ledger). Checkout holds stock BEFORE the card is charged
/// (<see cref="ReserveAsync"/>, all or nothing); a cancelled, refused or abandoned checkout gives it back
/// (<see cref="ReleaseAsync"/>), a hold that outlives its window is swept (<see cref="ExpireDueAsync"/>), and a paid
/// order consumes it (<see cref="AllocateAsync"/> then <see cref="ConfirmAsync"/>). Every change is a movement in the
/// ledger; the quantities an order holds are its movements' net (reserved − released − expired − confirmed) per
/// inventory item, and the <see cref="StockReservation"/> row is the hold's lifecycle. Idempotent per order.
/// <para>
/// Concurrency: callers run in a REPEATABLE READ transaction (every consumer, via the EF outbox; the sweep and the
/// hold-release path open one). Two holds racing for the same item both write its counters, so the second fails with
/// <c>40001</c> and is retried on fresh data — stock can never be held twice. The reservation row's <c>Status</c> is a
/// concurrency token as well.
/// </para>
/// </summary>
public sealed class ReservationService(FulfillmentDbContext db, TimeProvider clock, AvailabilityNotifier availability)
{
    /// <summary>
    /// Hold every warehouse line for a checkout, or nothing. A line is held across active locations, most available
    /// first. Idempotent: an order that already has a reservation is answered from it (an ended one is not re-held).
    /// </summary>
    public async Task<ReserveOutcome> ReserveAsync(
        Guid tenantId, Guid orderId, IReadOnlyList<ReservationLine> lines, DateTimeOffset expiresAt, CancellationToken ct)
    {
        await using var scope = await availability.BeginAtomicAsync(ct);
        var existing = await db.StockReservations.SingleOrDefaultAsync(r => r.OrderId == orderId, ct);
        if (existing is not null)
        {
            // A retry of a reservation already made — or a reservation for a checkout already given up on (a
            // ReleaseStock tombstone): never hold stock for that.
            return existing.Status is StockReservationStatus.Active or StockReservationStatus.Confirmed
                ? ReserveOutcome.Held
                : new ReserveOutcome(false, []);
        }

        var demand = Demand(lines);
        if (demand.Count == 0)
        {
            return ReserveOutcome.Held;
        }

        var candidates = new Dictionary<(Guid, Guid?), List<InventoryItem>>();
        var shortages = new List<StockShortfall>();
        foreach (var ((productId, variantId), quantity) in demand)
        {
            var items = await AllocatableItemsAsync(tenantId, productId, variantId, ct);
            candidates[(productId, variantId)] = items;
            var available = items.Sum(i => i.Available);
            if (available < quantity)
            {
                shortages.Add(new StockShortfall(productId, variantId, quantity, available));
            }
        }

        if (shortages.Count > 0)
        {
            StockReservationMetrics.Reservation(reserved: false);
            return new ReserveOutcome(false, shortages);
        }

        var now = clock.GetUtcNow();
        db.StockReservations.Add(StockReservation.Hold(tenantId, orderId, expiresAt, now));
        foreach (var (key, quantity) in demand)
        {
            HoldFrom(candidates[key], quantity, orderId, now);
        }

        await db.SaveChangesAsync(ct);
        await availability.PublishAsync(tenantId, demand.Keys, ct);
        await scope.CommitAsync(ct);
        StockReservationMetrics.Reservation(reserved: true);
        return ReserveOutcome.Held;
    }

    /// <summary>
    /// Give an order's held stock back (a cancelled, refused or abandoned checkout). A confirmed or already-ended hold is
    /// left alone. With no hold at all, a release that knows the tenant leaves a tombstone, so a reservation request that
    /// arrives after it is refused. Returns whether stock went back.
    /// </summary>
    public async Task<bool> ReleaseAsync(Guid orderId, Guid? tenantId, string reason, CancellationToken ct)
    {
        await using var scope = await availability.BeginAtomicAsync(ct);
        var reservation = await db.StockReservations.SingleOrDefaultAsync(r => r.OrderId == orderId, ct);
        if (reservation is null)
        {
            if (tenantId is { } tenant)
            {
                db.StockReservations.Add(StockReservation.Tombstone(tenant, orderId, reason, clock.GetUtcNow()));
                await db.SaveChangesAsync(ct);
                await scope.CommitAsync(ct);
            }

            return false;
        }

        if (!reservation.IsActive)
        {
            return false;
        }

        var now = clock.GetUtcNow();
        var keys = await GiveBackAsync(reservation, InventoryMovementType.OrderCancelled, now, ct);
        reservation.Release(reason, now);
        await db.SaveChangesAsync(ct);
        await availability.PublishAsync(reservation.TenantId, keys, ct);
        await scope.CommitAsync(ct);
        StockReservationMetrics.Ended("released");
        return true;
    }

    /// <summary>
    /// Expire up to <paramref name="batchSize"/> checkout holds whose window has passed (oldest first): their stock goes
    /// back with a <c>ReservationExpired</c> movement. A paid order's hold has no expiry and is never picked. The caller
    /// owns the transaction (the sweep's REPEATABLE READ one). Returns the orders whose holds expired.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> ExpireDueAsync(DateTimeOffset now, int batchSize, CancellationToken ct)
    {
        await using var scope = await availability.BeginAtomicAsync(ct);
        var due = await db.StockReservations
            .Where(r => r.Status == StockReservationStatus.Active && r.ExpiresAt != null && r.ExpiresAt <= now)
            .OrderBy(r => r.ExpiresAt)
            .Take(batchSize)
            .ToListAsync(ct);
        if (due.Count == 0)
        {
            return [];
        }

        var keysByTenant = new Dictionary<Guid, HashSet<(Guid, Guid?)>>();
        foreach (var reservation in due)
        {
            var keys = await GiveBackAsync(reservation, InventoryMovementType.ReservationExpired, now, ct);
            reservation.Expire(now);
            if (!keysByTenant.TryGetValue(reservation.TenantId, out var set))
            {
                keysByTenant[reservation.TenantId] = set = [];
            }

            set.UnionWith(keys);
        }

        await db.SaveChangesAsync(ct);
        foreach (var (tenantId, keys) in keysByTenant)
        {
            await availability.PublishAsync(tenantId, keys, ct);
        }

        await scope.CommitAsync(ct);
        StockReservationMetrics.Ended("expired", due.Count);
        return due.Select(r => r.OrderId).ToList();
    }

    /// <summary>
    /// A paid order: make its hold cover every warehouse line and pin it (a paid order's hold never expires). What the
    /// hold already covers counts only up to what is still on hand at each item (stock corrected below its holds is not
    /// there to ship); any gap is topped up from sellable stock. Returns the lines still short — empty when the order
    /// can be fulfilled. Stock topped up for a short order stays held for it (it was paid for first).
    /// </summary>
    public async Task<IReadOnlyList<StockShortfall>> AllocateAsync(
        Guid tenantId, Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct)
    {
        await using var scope = await availability.BeginAtomicAsync(ct);
        var demand = Demand(lines);
        var reservation = await db.StockReservations.SingleOrDefaultAsync(r => r.OrderId == orderId, ct);
        if (reservation?.Status == StockReservationStatus.Confirmed || demand.Count == 0)
        {
            return [];
        }

        var now = clock.GetUtcNow();
        if (reservation is null)
        {
            // No checkout hold: an order placed before ADR-0078, or one whose hold request never arrived.
            db.StockReservations.Add(StockReservation.Hold(tenantId, orderId, expiresAt: null, now));
        }
        else
        {
            reservation.PinForPaidOrder(now);
        }

        var held = await HeldByItemAsync(orderId, ct);
        var heldItems = await ItemsAsync(held.Keys, ct);
        var shortages = new List<StockShortfall>();
        var toppedUp = false;
        foreach (var ((productId, variantId), quantity) in demand)
        {
            var items = await AllocatableItemsAsync(tenantId, productId, variantId, ct);
            var covered = heldItems
                .Where(i => i.ProductId == productId && i.VariantId == variantId)
                .Sum(i => Math.Min(held[i.Id], i.QuantityOnHand));
            var need = quantity - covered;
            if (need > 0)
            {
                var taken = HoldFrom(items, need, orderId, now);
                toppedUp |= taken > 0;
                need -= taken;
            }

            if (need > 0)
            {
                shortages.Add(new StockShortfall(productId, variantId, quantity, quantity - need));
            }
        }

        await db.SaveChangesAsync(ct);
        if (toppedUp)
        {
            await availability.PublishAsync(tenantId, demand.Keys, ct);
        }

        await scope.CommitAsync(ct);
        return shortages;
    }

    /// <summary>
    /// Consume a paid order's hold into the sale: on-hand goes down by exactly the ordered quantities, and anything held
    /// beyond them is released. Allocates first, so it never ships stock that is not there — if the order is still short
    /// it throws (callers place the order on an Inventory hold before fulfilling; a throw here means a race, and the
    /// consumer's retry re-evaluates it). Idempotent per order.
    /// </summary>
    public async Task ConfirmAsync(Guid tenantId, Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct)
    {
        await using var scope = await availability.BeginAtomicAsync(ct);
        var reservation = await db.StockReservations.SingleOrDefaultAsync(r => r.OrderId == orderId, ct);
        if (reservation?.Status == StockReservationStatus.Confirmed
            || (reservation is null && await HasMovementAsync(orderId, InventoryMovementType.OrderConfirmed, ct)))
        {
            return; // already consumed (the second check: an order confirmed before ADR-0078)
        }

        var shortages = await AllocateAsync(tenantId, orderId, lines, ct);
        if (shortages.Count > 0)
        {
            throw new FulfillmentRuleException(
                $"Order {orderId} is short of stock ({shortages.Count} line(s)); it must be held, not fulfilled.");
        }

        reservation ??= await db.StockReservations.SingleAsync(r => r.OrderId == orderId, ct);
        var now = clock.GetUtcNow();
        var held = await HeldByItemAsync(orderId, ct);
        var items = await ItemsAsync(held.Keys, ct);
        foreach (var ((productId, variantId), quantity) in Demand(lines))
        {
            var remaining = quantity;
            foreach (var item in items.Where(i => i.ProductId == productId && i.VariantId == variantId)
                         .OrderByDescending(i => Math.Min(held[i.Id], i.QuantityOnHand)))
            {
                var take = Math.Min(remaining, Math.Min(held[item.Id], item.QuantityOnHand));
                if (take <= 0)
                {
                    continue;
                }

                item.ConfirmReservation(take, now);
                db.InventoryMovements.Add(InventoryMovement.For(
                    item, InventoryMovementType.OrderConfirmed, take, InventoryReferenceType.Order, orderId, now));
                held[item.Id] -= take;
                remaining -= take;
            }

            if (remaining > 0)
            {
                throw new FulfillmentRuleException($"Order {orderId}: {remaining} unit(s) of product {productId} could not be consumed.");
            }
        }

        // Held beyond what was consumed (stock corrected below a hold, then topped up elsewhere): give it back.
        foreach (var item in items.Where(i => held[i.Id] > 0))
        {
            item.Release(held[item.Id], now);
            db.InventoryMovements.Add(InventoryMovement.For(
                item, InventoryMovementType.OrderCancelled, held[item.Id], InventoryReferenceType.Order, orderId, now));
        }

        reservation.Confirm(now);
        await db.SaveChangesAsync(ct);
        await availability.PublishAsync(tenantId, items.Select(i => (i.ProductId, i.VariantId)), ct);
        await scope.CommitAsync(ct);
    }

    /// <summary>The order's current holds per inventory item, from the movement ledger (only items still holding stock).</summary>
    public async Task<Dictionary<Guid, int>> HeldByItemAsync(Guid orderId, CancellationToken ct)
    {
        var moves = await db.InventoryMovements.AsNoTracking()
            .Where(m => m.ReferenceId == orderId && m.ReferenceType == InventoryReferenceType.Order)
            .Select(m => new { m.InventoryItemId, m.Type, m.Quantity })
            .ToListAsync(ct);
        return moves
            .GroupBy(m => m.InventoryItemId)
            .Select(g => (Item: g.Key, Held: g.Sum(m => m.Type switch
            {
                InventoryMovementType.OrderReserved => m.Quantity,
                InventoryMovementType.OrderCancelled or InventoryMovementType.ReservationExpired
                    or InventoryMovementType.OrderConfirmed => -m.Quantity,
                _ => 0,
            })))
            .Where(x => x.Held > 0)
            .ToDictionary(x => x.Item, x => x.Held);
    }

    private async Task<List<(Guid, Guid?)>> GiveBackAsync(
        StockReservation reservation, InventoryMovementType type, DateTimeOffset now, CancellationToken ct)
    {
        var held = await HeldByItemAsync(reservation.OrderId, ct);
        var items = await ItemsAsync(held.Keys, ct);
        foreach (var item in items)
        {
            item.Release(held[item.Id], now);
            db.InventoryMovements.Add(InventoryMovement.For(
                item, type, held[item.Id], InventoryReferenceType.Order, reservation.OrderId, now));
        }

        return items.Select(i => (i.ProductId, i.VariantId)).Distinct().ToList();
    }

    /// <summary>Hold up to <paramref name="quantity"/> from <paramref name="items"/>, most available first; returns what was held.</summary>
    private int HoldFrom(List<InventoryItem> items, int quantity, Guid orderId, DateTimeOffset now)
    {
        var remaining = quantity;
        foreach (var item in items.OrderByDescending(i => i.Available))
        {
            if (remaining <= 0)
            {
                break;
            }

            var take = Math.Min(item.Available, remaining);
            if (take <= 0)
            {
                continue;
            }

            item.Reserve(take, now);
            db.InventoryMovements.Add(InventoryMovement.For(
                item, InventoryMovementType.OrderReserved, take, InventoryReferenceType.Order, orderId, now));
            remaining -= take;
        }

        return quantity - remaining;
    }

    /// <summary>
    /// Order lines summed per (product, variant); non-positive quantities ignored. A single-SKU product's line may carry
    /// the empty variant id (Ordering's synthetic default variant) — stock for it is kept under a null variant.
    /// </summary>
    private static Dictionary<(Guid ProductId, Guid? VariantId), int> Demand(IEnumerable<ReservationLine> lines) =>
        lines.Where(l => l.Quantity > 0)
            .GroupBy(l => (l.ProductId, l.VariantId == Guid.Empty ? null : l.VariantId))
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));

    private Task<List<InventoryItem>> ItemsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.ToList();
        return db.InventoryItems.Where(i => list.Contains(i.Id)).ToListAsync(ct);
    }

    /// <summary>
    /// Restock returned items (mt4_8): increment on-hand at the given location (create the row if
    /// missing) and record a Returned movement. Idempotent by reference; partial returns are just
    /// the subset of lines supplied.
    /// </summary>
    public async Task RestockAsync(Guid tenantId, Guid referenceId, IReadOnlyList<RestockLine> items, CancellationToken ct,
        Func<CancellationToken, Task>? staged = null)
    {
        await using var scope = await availability.BeginAtomicAsync(ct);
        if (await HasMovementAsync(referenceId, InventoryMovementType.Returned, ct))
        {
            return;
        }

        var now = clock.GetUtcNow();
        var keys = new List<(Guid ProductId, Guid? VariantId)>();
        foreach (var line in items.Where(l => l.Quantity > 0))
        {
            var item = await db.InventoryItems.SingleOrDefaultAsync(
                i => i.TenantId == tenantId && i.LocationId == line.LocationId
                     && i.ProductId == line.ProductId && i.VariantId == line.VariantId, ct);
            if (item is null)
            {
                item = InventoryItem.Create(tenantId, line.LocationId, line.ProductId, line.VariantId, line.Quantity, now);
                db.InventoryItems.Add(item);
            }
            else
            {
                item.Adjust(line.Quantity, now);
            }

            db.InventoryMovements.Add(InventoryMovement.For(
                item, InventoryMovementType.Returned, line.Quantity, InventoryReferenceType.Refund, referenceId, now));
            keys.Add((line.ProductId, line.VariantId));
        }

        if (staged is not null)
        {
            await staged(ct); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(ct);
        await availability.PublishAsync(tenantId, keys, ct);
        await scope.CommitAsync(ct);
    }

    private Task<bool> HasMovementAsync(Guid referenceId, InventoryMovementType type, CancellationToken ct) =>
        db.InventoryMovements.AnyAsync(m => m.ReferenceId == referenceId && m.Type == type, ct);

    private Task<List<InventoryItem>> AllocatableItemsAsync(Guid tenantId, Guid productId, Guid? variantId, CancellationToken ct) =>
        db.InventoryItems
            .Where(i => i.TenantId == tenantId && i.ProductId == productId && i.VariantId == variantId)
            .Join(db.InventoryLocations.Where(l => l.Status == LocationStatus.Active),
                i => i.LocationId, l => l.Id, (i, _) => i)
            .ToListAsync(ct);
}
