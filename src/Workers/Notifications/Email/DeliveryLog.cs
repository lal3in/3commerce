using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Workers.Notifications.Domain;
using ThreeCommerce.Workers.Notifications.Infrastructure;

namespace ThreeCommerce.Workers.Notifications.Email;

/// <summary>Records an email that could not be attempted at all (e.g. no known recipient) as a Failed delivery, so it is visible in Mission Control.</summary>
public sealed class DeliveryLog(IServiceScopeFactory scopes, TimeProvider clock)
{
    public async Task RecordFailureAsync(string recipient, string subject, string? reference, string error)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        db.Deliveries.Add(new NotificationDelivery
        {
            Id = Guid.CreateVersion7(),
            Channel = "email",
            Recipient = recipient,
            Subject = subject,
            Reference = reference,
            Status = NotificationStatus.Failed,
            Error = error.Length > 1000 ? error[..1000] : error,
            OccurredAt = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(CancellationToken.None);
    }
}

/// <summary>Purges order→email rows past retention — personal data is not kept forever (ADR-0102).</summary>
public sealed class OrderEmailRetentionService(IServiceScopeFactory scopes, IConfiguration config, TimeProvider clock, ILogger<OrderEmailRetentionService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PurgeAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Order email retention purge failed; will retry");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public async Task PurgeAsync(CancellationToken ct)
    {
        var days = config.GetValue("Notifications:OrderEmailRetentionDays", 180);
        var cutoff = clock.GetUtcNow().AddDays(-days);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        var removed = await db.OrderEmails.Where(x => x.RecordedAt < cutoff).ExecuteDeleteAsync(ct);
        if (removed > 0)
        {
            logger.LogInformation("Purged {Count} order email rows older than {Days} days", removed, days);
        }
    }
}
