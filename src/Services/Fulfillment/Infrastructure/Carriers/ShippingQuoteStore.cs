using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Fulfillment.Domain.Carriers;

namespace ThreeCommerce.Fulfillment.Infrastructure.Carriers;

/// <summary>
/// The quotes Fulfillment handed out (ADR-0071). <see cref="RecordAsync"/> persists every rate of a cart's quote — with the
/// cart signature its server-built parcels belong to (ADR-0080) — so checkout
/// can later charge shipping from the row it names (<see cref="FindAsync"/>, over the bus) rather than from an amount
/// the client posts. Quotes are anonymous and short-lived, so each recording also prunes rows that expired more than
/// <see cref="Retention"/> ago — an index on <c>ExpiresAt</c> keeps that a range delete.
/// </summary>
public sealed class ShippingQuoteStore(FulfillmentDbContext db, TimeProvider clock)
{
    /// <summary>How long an expired quote is kept (for a late checkout to get "expired" rather than "unknown").</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(1);

    public async Task<IReadOnlyList<ShippingQuote>> RecordAsync(
        Guid tenantId, Guid? storefrontId, ShipAddress destination, IReadOnlyList<CarrierRate> rates,
        DateTimeOffset expiresAt, string cartSignature, int parcelWeightGrams, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var cutoff = now - Retention;
        await db.ShippingQuotes.Where(q => q.ExpiresAt < cutoff).ExecuteDeleteAsync(ct);

        var quotes = rates
            .Select(rate => ShippingQuote.From(tenantId, storefrontId, rate, destination, now, expiresAt, cartSignature, parcelWeightGrams))
            .ToList();
        db.ShippingQuotes.AddRange(quotes);
        await db.SaveChangesAsync(ct);
        return quotes;
    }

    /// <summary>The tenant's quote with this id, or null — another tenant's quote is reported as not found.</summary>
    public Task<ShippingQuote?> FindAsync(Guid quoteId, Guid tenantId, CancellationToken ct) =>
        db.ShippingQuotes.AsNoTracking().FirstOrDefaultAsync(q => q.Id == quoteId && q.TenantId == tenantId, ct);
}
