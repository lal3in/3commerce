using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Identity;

namespace ThreeCommerce.Payments.Infrastructure.Consumers;

/// <summary>
/// A user's verified email was changed (audit F-Q, ADR-0099): the subscriptions and usage charges keyed to the old address
/// follow the person to the new one — otherwise whoever next registers the freed address could see and pay them — and the
/// member's payment vault (found by user id, an RLS table) records the new address so a metered charge still finds their
/// default card. Set-based updates, so a redelivery changes nothing. Logs counts, never the addresses.
/// </summary>
public sealed class PaymentsEmailChangedConsumer(PaymentsDbContext db, ILogger<PaymentsEmailChangedConsumer> logger)
    : IConsumer<UserEmailChanged>
{
    public async Task Consume(ConsumeContext<UserEmailChanged> context)
    {
        var m = context.Message;
        var ct = context.CancellationToken;
        var subscriptions = await db.Subscriptions
            .Where(s => s.TenantId == m.TenantId && s.CustomerEmail == m.OldEmail)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CustomerEmail, m.NewEmail), ct);
        var charges = await db.UsageCharges
            .Where(c => c.TenantId == m.TenantId && c.CustomerEmail == m.OldEmail)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CustomerEmail, m.NewEmail), ct);
        var vaults = await PaymentsTenantScope.RunAsync(db, m.TenantId, () => db.PaymentCustomers
            .Where(c => c.TenantId == m.TenantId && c.UserId == m.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Email, m.NewEmail), ct), ct, m.UserId);
        logger.LogInformation(
            "Re-keyed {Subscriptions} subscription(s), {Charges} usage charge(s) and {Vaults} payment vault(s) of user {UserId} (tenant {TenantId}) to their new email",
            subscriptions, charges, vaults, m.UserId, m.TenantId);
    }
}
