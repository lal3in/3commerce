using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Identity;

namespace ThreeCommerce.Entitlement.Infrastructure;

/// <summary>
/// A user's verified email was changed (audit F-Q, ADR-0099): their access follows the person, so every entitlement keyed to
/// the old address in that tenant is re-keyed to the new one — otherwise whoever next registers the freed address would be
/// shown it. A set-based update, so a redelivery (nothing left under the old address) changes nothing. Logs counts, never
/// the addresses.
/// </summary>
public sealed class EntitlementEmailChangedConsumer(EntitlementDbContext db, ILogger<EntitlementEmailChangedConsumer> logger)
    : IConsumer<UserEmailChanged>
{
    public async Task Consume(ConsumeContext<UserEmailChanged> context)
    {
        var m = context.Message;
        var moved = await db.Entitlements
            .Where(e => e.TenantId == m.TenantId && e.CustomerEmail == m.OldEmail)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CustomerEmail, m.NewEmail), context.CancellationToken);
        if (moved > 0)
        {
            logger.LogInformation("Re-keyed {Count} entitlement(s) of user {UserId} (tenant {TenantId}) to their new email", moved, m.UserId, m.TenantId);
        }
    }
}
