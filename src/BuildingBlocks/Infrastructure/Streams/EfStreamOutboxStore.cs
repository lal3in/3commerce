using Microsoft.EntityFrameworkCore;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Streams;

public sealed class EfStreamOutboxStore<TDbContext> : IStreamOutboxStore
    where TDbContext : DbContext
{
    /// <summary>How long a claimed row stays invisible to other relays; a crashed relay's rows come back after it.</summary>
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(2);

    private readonly TDbContext db;
    private readonly TimeSpan lease;

    public EfStreamOutboxStore(TDbContext db)
        : this(db, DefaultLease)
    {
    }

    public EfStreamOutboxStore(TDbContext db, TimeSpan lease)
    {
        this.db = db;
        this.lease = lease;
    }

    public async Task AddAsync(StreamOutboxMessage message, CancellationToken cancellationToken = default) =>
        await db.Set<StreamOutboxMessage>().AddAsync(message, cancellationToken);

    public async Task<IReadOnlyList<StreamOutboxMessage>> ClaimBatchAsync(int batchSize, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "Batch size must be positive.");

        // Claim = lease: ONE statement locks the due rows (FOR UPDATE SKIP LOCKED, so a concurrent relay skips them)
        // and pushes their AvailableAt past the lease. The relay's MarkPublished / MarkFailed then overwrite it; if
        // the relay dies the lease simply expires and the row is due again. Schema-qualified from the model (ADR-0022).
        var entity = db.Model.FindEntityType(typeof(StreamOutboxMessage))!;
        var table = entity.GetTableName()!;
        var schema = entity.GetSchema() ?? db.Model.GetDefaultSchema();
        var qualified = schema is null ? $"\"{table}\"" : $"\"{schema}\".\"{table}\"";
        var leaseUntil = now.Add(lease);

        // The only interpolated part is the table name taken from the EF model, never user input.
        var sql = $$"""
                UPDATE {{qualified}} SET "AvailableAt" = {0}
                WHERE "Id" IN (
                    SELECT "Id" FROM {{qualified}}
                    WHERE "PublishedAt" IS NULL AND "AvailableAt" <= {1}
                    ORDER BY "AvailableAt", "Id"
                    LIMIT {2}
                    FOR UPDATE SKIP LOCKED)
                RETURNING "Id" AS "Value"
                """;
        var ids = await db.Database.SqlQueryRaw<Guid>(sql, leaseUntil, now, batchSize)
            .ToListAsync(cancellationToken);
        if (ids.Count == 0)
            return [];

        return await db.Set<StreamOutboxMessage>()
            .Where(x => ids.Contains(x.Id))
            .OrderBy(x => x.OccurredAt)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => db.SaveChangesAsync(cancellationToken);
}
