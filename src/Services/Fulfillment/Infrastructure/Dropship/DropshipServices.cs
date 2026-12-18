using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Fulfillment.Domain.Dropship;

namespace ThreeCommerce.Fulfillment.Infrastructure.Dropship;

/// <summary>Deterministic keyless dropship provider for tests/dev (mt4_4b): accepts + returns tracking.</summary>
public sealed class FakeSupplierOrderProvider : ISupplierOrderProvider
{
    // Honours the idempotency key like a real supplier API: a repeat submit returns the first result (same tracking).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SupplierOrderResult> _byKey = new();

    public string Key => "fake";

    public Task<SupplierOrderResult> SubmitAsync(SupplierOrderRequest request, CancellationToken ct)
    {
        SupplierOrderResult Create() => new(
            Accepted: true,
            ExternalReference: "EXT-" + request.OrderId.ToString("N")[..8].ToUpperInvariant(),
            TrackingNumber: "FDS" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(),
            Carrier: "FakeDropshipCarrier",
            FailureReason: null);
        return Task.FromResult(request.IdempotencyKey is { Length: > 0 } key ? _byKey.GetOrAdd(key, _ => Create()) : Create());
    }
}

/// <summary>
/// Forwards dropship orders to a supplier (mt4_4b): create a SupplierOrder, submit via the provider,
/// record acceptance/tracking. Idempotent per (order, supplier) so a redelivered confirm is safe.
/// </summary>
public sealed class SupplierOrderService(
    FulfillmentDbContext db, DbContextOptions<FulfillmentDbContext> options, TimeProvider clock, ISupplierOrderProvider provider)
{
    /// <summary>
    /// Commit the SupplierOrder (Requested/Pending) FIRST on its own context — independent of the caller's consumer
    /// transaction — then call the supplier with an idempotency key of (order, supplier), then record the result. A later
    /// failure in the caller (second supplier, shipment insert) rolls back only the caller's work: the row survives, and
    /// the redelivery resumes it (re-submitting with the SAME key, so the supplier dedupes) instead of placing a second
    /// order (audit money F16). Idempotent per (order, supplier).
    /// </summary>
    public async Task<SupplierOrder> ForwardAsync(Guid tenantId, SupplierOrderRequest request, CancellationToken ct)
    {
        await using var own = new FulfillmentDbContext(options);
        var row = await own.SupplierOrders
            .FirstOrDefaultAsync(o => o.OrderId == request.OrderId && o.SupplierId == request.SupplierId, ct);
        if (row is null)
        {
            row = SupplierOrder.Request(tenantId, request.OrderId, request.SupplierId, clock.GetUtcNow());
            own.SupplierOrders.Add(row);
            try
            {
                await own.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A concurrent forward won the unique (order, supplier) index: resume its row.
                own.ChangeTracker.Clear();
                row = await own.SupplierOrders.FirstAsync(o => o.OrderId == request.OrderId && o.SupplierId == request.SupplierId, ct);
            }
        }

        if (row.Status != SupplierOrderStatus.Requested)
        {
            return row; // already submitted (Accepted / TrackingReceived / Failed)
        }

        var result = await provider.SubmitAsync(request with { IdempotencyKey = $"{request.OrderId:N}:{request.SupplierId:N}" }, ct);
        row.Apply(result, clock.GetUtcNow());
        await own.SaveChangesAsync(ct);
        return row;
    }

    public Task<List<SupplierOrder>> ListAsync(Guid tenantId, Guid? orderId, CancellationToken ct)
    {
        var query = db.SupplierOrders.AsNoTracking().Where(o => o.TenantId == tenantId);
        if (orderId is { } oid)
        {
            query = query.Where(o => o.OrderId == oid);
        }

        return query.OrderByDescending(o => o.CreatedAt).ToListAsync(ct);
    }
}

/// <summary>Supplier availability feed (mt4_4b): find-or-create per (supplier, product, variant).</summary>
public sealed class SupplierAvailabilityService(FulfillmentDbContext db, TimeProvider clock)
{
    public async Task<SupplierAvailability> SetAsync(
        Guid tenantId, Guid supplierId, Guid productId, Guid? variantId,
        SupplierStockStatus status, int? externalQuantity, string? supplierSku, CancellationToken ct,
        Func<SupplierAvailability, CancellationToken, Task>? staged = null)
    {
        var item = await db.SupplierAvailabilities.SingleOrDefaultAsync(
            a => a.TenantId == tenantId && a.SupplierId == supplierId
                && a.ProductId == productId && a.VariantId == variantId, ct);
        if (item is null)
        {
            item = SupplierAvailability.Create(tenantId, supplierId, productId, variantId, clock.GetUtcNow());
            db.SupplierAvailabilities.Add(item);
        }

        item.Update(status, externalQuantity, supplierSku, clock.GetUtcNow());
        if (staged is not null)
        {
            await staged(item, ct); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(ct);
        return item;
    }

    public Task<List<SupplierAvailability>> ListAsync(Guid tenantId, Guid? supplierId, Guid? productId, CancellationToken ct)
    {
        var query = db.SupplierAvailabilities.AsNoTracking().Where(a => a.TenantId == tenantId);
        if (supplierId is { } sid)
        {
            query = query.Where(a => a.SupplierId == sid);
        }

        if (productId is { } pid)
        {
            query = query.Where(a => a.ProductId == pid);
        }

        return query.ToListAsync(ct);
    }
}
