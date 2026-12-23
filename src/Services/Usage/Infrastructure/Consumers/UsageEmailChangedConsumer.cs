using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Identity;

namespace ThreeCommerce.Usage.Infrastructure.Consumers;

/// <summary>
/// A user's verified email was changed (audit F-Q, ADR-0099): their metered balances (and the usage records under them)
/// follow the person, so each balance keyed to the old address is re-keyed to the new one. Balances are unique per
/// (tenant, email, meter): a meter the new address already has a balance for is left where it is (logged, not merged — the
/// two balances' quotas and charge state are not ours to add up); it stays hidden from whoever registers the old address
/// until that address is verified (audit F-C). Idempotent: a redelivery finds nothing under the old address.
/// </summary>
public sealed class UsageEmailChangedConsumer(UsageDbContext db, ILogger<UsageEmailChangedConsumer> logger)
    : IConsumer<UserEmailChanged>
{
    public async Task Consume(ConsumeContext<UserEmailChanged> context)
    {
        var m = context.Message;
        var ct = context.CancellationToken;
        var taken = await db.UsageBalances
            .Where(b => b.TenantId == m.TenantId && b.CustomerEmail == m.NewEmail)
            .Select(b => b.Meter)
            .ToListAsync(ct);
        var balanceIds = await db.UsageBalances
            .Where(b => b.TenantId == m.TenantId && b.CustomerEmail == m.OldEmail && !taken.Contains(b.Meter))
            .Select(b => b.Id)
            .ToListAsync(ct);
        if (balanceIds.Count == 0)
        {
            return;
        }

        await db.UsageRecords
            .Where(r => r.TenantId == m.TenantId && balanceIds.Contains(r.BalanceId))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CustomerEmail, m.NewEmail), ct);
        await db.UsageBalances
            .Where(b => balanceIds.Contains(b.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.CustomerEmail, m.NewEmail), ct);
        logger.LogInformation("Re-keyed {Count} usage balance(s) of user {UserId} (tenant {TenantId}) to their new email", balanceIds.Count, m.UserId, m.TenantId);
    }
}
