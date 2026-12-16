using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Entitlement.Domain;

namespace ThreeCommerce.Entitlement.Infrastructure;

/// <summary>
/// The money for a recurring purchase went back (a full refund or a lost chargeback, audit E3 / money F21, decision D2,
/// ADR-0096): cancels the order's access — every entitlement of the order, or only the named product lines (a renewal's
/// own charge). Idempotent: an entitlement already cancelled is left alone, so a redelivery (or a refund and a chargeback
/// of the same order) changes nothing more.
/// </summary>
public sealed class EntitlementRevocationConsumer(EntitlementDbContext db, ILogger<EntitlementRevocationConsumer> logger)
    : IConsumer<EntitlementsRevoked>
{
    public async Task Consume(ConsumeContext<EntitlementsRevoked> context)
    {
        var m = context.Message;
        var ct = context.CancellationToken;
        var entitlements = await db.Entitlements
            .Where(e => e.OrderId == m.OrderId && e.TenantId == m.TenantId && e.Status != EntitlementStatus.Cancelled)
            .ToListAsync(ct);
        var revoked = entitlements
            .Where(e => m.Lines is null || m.Lines.Any(l => l.ProductId == e.ProductId && l.VariantId == e.VariantId))
            .ToList();
        if (revoked.Count == 0)
        {
            return;
        }

        foreach (var entitlement in revoked)
        {
            entitlement.Cancel();
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Revoked {Count} entitlement(s) of order {OrderId} (tenant {TenantId}): its payment was {Reason}",
            revoked.Count, m.OrderId, m.TenantId, m.Reason);
    }
}
