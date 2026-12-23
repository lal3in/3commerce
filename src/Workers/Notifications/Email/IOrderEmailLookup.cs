using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Workers.Notifications.Domain;
using ThreeCommerce.Workers.Notifications.Infrastructure;

namespace ThreeCommerce.Workers.Notifications.Email;

/// <summary>
/// TrackingAssigned carries no email; the worker keeps the order→email mapping from OrderConfirmed in
/// <c>notifications.order_emails</c> (durable — audit E9/F9, ADR-0102).
/// </summary>
public interface IOrderEmailLookup
{
    public Task RememberAsync(Guid orderId, string email, CancellationToken ct = default);
    public Task<string?> EmailForOrderAsync(Guid orderId, CancellationToken ct = default);
}

public sealed class EfOrderEmailLookup(NotificationsDbContext db, TimeProvider clock) : IOrderEmailLookup
{
    public async Task RememberAsync(Guid orderId, string email, CancellationToken ct = default)
    {
        var row = await db.OrderEmails.FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (row is null)
        {
            db.OrderEmails.Add(new OrderEmail { OrderId = orderId, Email = email, RecordedAt = clock.GetUtcNow() });
        }
        else
        {
            row.Email = email;
            row.RecordedAt = clock.GetUtcNow();
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> EmailForOrderAsync(Guid orderId, CancellationToken ct = default) =>
        await db.OrderEmails.AsNoTracking().Where(x => x.OrderId == orderId).Select(x => x.Email).FirstOrDefaultAsync(ct);
}
