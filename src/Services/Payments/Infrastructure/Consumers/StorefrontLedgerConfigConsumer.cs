using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.Payments.Domain.Ledger;

namespace ThreeCommerce.Payments.Infrastructure.Consumers;

/// <summary>
/// Keeps Payments' local copy of each storefront's ledger account codes (phase 2, ADR-0008), fed by
/// Catalog's <see cref="StorefrontConfigChanged"/>, plus its tax rate + inclusiveness (ADR-0063 P4). Upsert per storefront; an event from an older
/// Catalog that carries no codes is ignored so it never blanks an existing projection. Versioned by <c>AsOf</c>
/// (ADR-0100): an older snapshot is dropped, so a renewal never charges a superseded tax rate.
/// </summary>
public sealed class StorefrontLedgerConfigConsumer(PaymentsDbContext db, TimeProvider time) : IConsumer<StorefrontConfigChanged>
{
    public async Task Consume(ConsumeContext<StorefrontConfigChanged> context)
    {
        var m = context.Message;
        if (string.IsNullOrWhiteSpace(m.RevenueAccountCode))
        {
            return; // pre-phase-2 Catalog; leave any existing row untouched
        }

        var row = await db.StorefrontLedgerAccounts.SingleOrDefaultAsync(x => x.StorefrontId == m.StorefrontId, context.CancellationToken);
        if (row is null)
        {
            db.StorefrontLedgerAccounts.Add(new StorefrontLedgerAccounts
            {
                StorefrontId = m.StorefrontId,
                TenantId = m.TenantId == Guid.Empty ? null : m.TenantId, // whose books the store's postings are (ADR-0091)
                ReceivableAccountCode = m.ReceivableAccountCode,
                RevenueAccountCode = m.RevenueAccountCode,
                TaxAccountCode = m.TaxAccountCode,
                ShippingAccountCode = string.IsNullOrWhiteSpace(m.ShippingAccountCode) ? null : m.ShippingAccountCode,
                TaxRateBasisPoints = m.TaxRateBasisPoints,
                TaxInclusive = m.TaxInclusive,
                TaxJurisdiction = m.TaxJurisdiction?.Trim().ToUpperInvariant() ?? string.Empty,
                UpdatedAt = time.GetUtcNow(),
                ConfigAsOf = ProjectionVersion.Normalize(m.AsOf),
            });
        }
        else if (!ProjectionVersion.Accepts(row.ConfigAsOf, m.AsOf))
        {
            return; // an older (overtaken or retried) snapshot: the row already holds newer config (ADR-0100)
        }
        else
        {
            row.TenantId = m.TenantId == Guid.Empty ? row.TenantId : m.TenantId;
            row.ReceivableAccountCode = m.ReceivableAccountCode;
            row.RevenueAccountCode = m.RevenueAccountCode;
            row.TaxAccountCode = m.TaxAccountCode;
            row.ShippingAccountCode = string.IsNullOrWhiteSpace(m.ShippingAccountCode) ? null : m.ShippingAccountCode;
            // The tax terms ride the same event (ADR-0063 P4): renewals and usage charges resolve the rate in
            // force at the charge from here, the way checkout resolves it from Ordering's StorefrontTaxCopy.
            row.TaxRateBasisPoints = m.TaxRateBasisPoints;
            row.TaxInclusive = m.TaxInclusive;
            row.TaxJurisdiction = m.TaxJurisdiction?.Trim().ToUpperInvariant() ?? string.Empty; // the home state (ADR-0063 § 16)
            row.UpdatedAt = time.GetUtcNow();
            row.ConfigAsOf = ProjectionVersion.Next(row.ConfigAsOf, m.AsOf);
        }

        await db.SaveChangesAsync(context.CancellationToken);
    }
}
