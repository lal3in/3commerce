using Microsoft.EntityFrameworkCore;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Streams;

/// <summary>A consumed stream event id, kept so a restart or rebalance replay is recognised as a duplicate.</summary>
public sealed class StreamProcessedEvent
{
    public Guid EventId { get; set; }
    public DateTimeOffset ProcessedAt { get; set; }
}

/// <summary>Durable <see cref="IStreamProcessedEventStore"/> over the consuming service's own database.</summary>
public sealed class EfStreamProcessedEventStore<TDbContext> : IStreamProcessedEventStore
    where TDbContext : DbContext
{
    private readonly TDbContext db;
    private readonly TimeProvider timeProvider;

    public EfStreamProcessedEventStore(TDbContext db, TimeProvider timeProvider)
    {
        this.db = db;
        this.timeProvider = timeProvider;
    }

    public Task<bool> HasProcessedAsync(Guid eventId, CancellationToken cancellationToken = default) =>
        db.Set<StreamProcessedEvent>().AsNoTracking().AnyAsync(x => x.EventId == eventId, cancellationToken);

    public async Task MarkProcessedAsync(Guid eventId, CancellationToken cancellationToken = default)
    {
        db.Set<StreamProcessedEvent>().Add(new StreamProcessedEvent { EventId = eventId, ProcessedAt = timeProvider.GetUtcNow() });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            foreach (var entry in db.ChangeTracker.Entries<StreamProcessedEvent>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;

            // A concurrent consumer marked it first — same outcome; anything else is a real failure.
            if (!await db.Set<StreamProcessedEvent>().AsNoTracking().AnyAsync(x => x.EventId == eventId, cancellationToken))
                throw;
        }
    }
}
