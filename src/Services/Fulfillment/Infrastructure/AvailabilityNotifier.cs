using System.Data;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.Fulfillment.Domain;

namespace ThreeCommerce.Fulfillment.Infrastructure;

/// <summary>
/// Publishes the new sellable availability for affected (product, variant) keys so Catalog can
/// keep its read model in sync (ADR-0028 single stock owner). The message carries the absolute
/// quantity, so a lost/duplicated publish only makes the mirror briefly stale, never wrong.
/// <para>
/// Versioned (ADR-0100): the bus outbox delivers in parallel, so two notifications of one key can reach Catalog in
/// either order. Each key's <see cref="AvailabilityVersion"/> is incremented FIRST, in the same transaction as the read
/// and the outbox row; the row lock makes a concurrent notifier of the same key wait until this one commits, and it then
/// reads a quantity at least as new under a higher version. Catalog applies only a version not older than the one it
/// holds. Keys are locked in a fixed order, so two notifiers of overlapping keys cannot deadlock.
/// </para>
/// </summary>
public sealed class AvailabilityNotifier(FulfillmentDbContext db, IPublishEndpoint publisher)
{
    /// <summary>
    /// Audit E8 (ADR-0101): open the unit of work a stock change and its availability event share. A stock mutator calls
    /// this BEFORE touching stock, saves, calls <see cref="PublishAsync"/> and then <see cref="AtomicScope.CommitAsync"/>:
    /// the stock rows, the movement, the version counter and the outboxed event commit together or not at all, so a
    /// crash can never leave Catalog's mirror stale. Inside a caller's transaction (a consumer's outbox transaction, the
    /// expiry sweep) it is a no-op — that transaction is the unit.
    /// </summary>
    public async Task<AtomicScope> BeginAtomicAsync(CancellationToken ct) =>
        new(db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : null);

    public sealed class AtomicScope(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx) : IAsyncDisposable
    {
        public Task CommitAsync(CancellationToken ct) => tx?.CommitAsync(ct) ?? Task.CompletedTask;

        public ValueTask DisposeAsync() => tx?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    public async Task PublishAsync(
        Guid tenantId, IEnumerable<(Guid ProductId, Guid? VariantId)> keys, CancellationToken ct)
    {
        var ordered = keys.Distinct()
            .OrderBy(k => k.ProductId)
            .ThenBy(k => k.VariantId ?? Guid.Empty)
            .ToList();
        if (ordered.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            return;
        }

        // Inside a caller's transaction (a consumer's outbox transaction, a hold release) the counter lock is held until
        // that commits. Otherwise this opens its own READ COMMITTED transaction, so the read after the lock sees every
        // stock change committed before it.
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : null;

        foreach (var key in ordered)
        {
            var version = await NextVersionAsync(tenantId, key.ProductId, key.VariantId, ct);
            var rows = await db.InventoryItems.AsNoTracking()
                .Where(i => i.TenantId == tenantId && i.ProductId == key.ProductId && i.VariantId == key.VariantId)
                .Join(db.InventoryLocations.AsNoTracking().Where(l => l.Status == LocationStatus.Active),
                    i => i.LocationId, l => l.Id, (i, _) => new { i.QuantityOnHand, i.QuantityReserved })
                .ToListAsync(ct);
            var available = rows.Sum(r => Math.Max(0, r.QuantityOnHand - r.QuantityReserved));
            await publisher.Publish(
                new InventoryAvailabilityChanged(tenantId, key.ProductId, key.VariantId, available, version), ct);
        }

        // The bus outbox (AddServiceBus<TDbContext> → UseBusOutbox) captures Publish into outbox
        // rows on THIS DbContext — they only reach the broker when the context is saved. Every
        // caller invokes this notifier AFTER its own SaveChangesAsync (it must: availability is
        // computed from committed rows), so without this save the events are silently dropped
        // and Catalog's stock mirror never updates.
        await db.SaveChangesAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
    }

    // One atomic upsert: takes the key's row lock (held to commit) and returns the new version. The version is a hybrid
    // clock — the database clock in microseconds since the epoch, or the held version + 1 when that is larger — so it
    // strictly increases per key AND survives a restore of this database from a backup (a plain counter restarting at 1
    // would be ignored by Catalog until it overtook the old value). Schema-qualified (ADR-0022).
    private async Task<long> NextVersionAsync(Guid tenantId, Guid productId, Guid? variantId, CancellationToken ct)
    {
        var variantKey = variantId ?? Guid.Empty;
        var versions = await db.Database.SqlQuery<long>(
            $"""
            INSERT INTO fulfillment."AvailabilityVersions" AS v ("TenantId", "ProductId", "VariantKey", "Version")
            VALUES ({tenantId}, {productId}, {variantKey}, (extract(epoch FROM clock_timestamp()) * 1000000)::bigint)
            ON CONFLICT ("TenantId", "ProductId", "VariantKey") DO UPDATE
            SET "Version" = GREATEST(v."Version" + 1, (extract(epoch FROM clock_timestamp()) * 1000000)::bigint)
            RETURNING v."Version" AS "Value"
            """).ToListAsync(ct);
        return versions.Single();
    }
}
