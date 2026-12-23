using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Workers.Notifications.Domain;

namespace ThreeCommerce.Workers.Notifications.Infrastructure;

public sealed class NotificationsDbContext(DbContextOptions<NotificationsDbContext> options) : DbContext(options)
{
    public DbSet<NotificationDelivery> Deliveries => Set<NotificationDelivery>();
    public DbSet<OrderEmail> OrderEmails => Set<OrderEmail>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema("notifications"); // per-service named schema (ADR-0022)
        // MassTransit inbox/outbox (audit E9, ADR-0102): a redelivered message is dropped by the consumer inbox, so a
        // customer never gets the same email twice from a broker redelivery.
        modelBuilder.AddInboxStateEntity();
        modelBuilder.AddOutboxMessageEntity();
        modelBuilder.AddOutboxStateEntity();

        var orderEmail = modelBuilder.Entity<OrderEmail>();
        orderEmail.ToTable("order_emails");
        orderEmail.HasKey(x => x.OrderId);
        orderEmail.Property(x => x.OrderId).ValueGeneratedNever();
        orderEmail.Property(x => x.Email).HasMaxLength(320);
        orderEmail.HasIndex(x => x.RecordedAt);

        var delivery = modelBuilder.Entity<NotificationDelivery>();
        delivery.ToTable("deliveries");
        delivery.HasKey(x => x.Id);
        delivery.Property(x => x.Channel).HasMaxLength(32);
        delivery.Property(x => x.Recipient).HasMaxLength(320);
        delivery.Property(x => x.Subject).HasMaxLength(400);
        delivery.Property(x => x.Error).HasMaxLength(1000);
        delivery.Property(x => x.Reference).HasMaxLength(200);
        delivery.HasIndex(x => x.OccurredAt);
        delivery.HasIndex(x => x.Status);
        delivery.HasIndex(x => x.Reference);
    }
}
