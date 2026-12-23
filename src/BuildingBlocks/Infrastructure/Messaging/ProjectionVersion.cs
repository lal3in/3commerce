namespace ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;

/// <summary>
/// The one ordering rule of a "current truth" read model (ADR-0100). The bus outbox
/// delivers batches in parallel, so queue order is not publish order (<see cref="MassTransitExtensions.OutboxDeliveryIsolation"/>),
/// and a retried first delivery can land after a second one. Every event that overwrites a projection therefore carries
/// the publisher's version — an <c>AsOf</c> (the entity's <c>UpdatedAt</c>, the time the publisher read the state) or a
/// monotonic <c>Version</c> — and the consumer applies a message only when it is not older than what it holds:
/// <list type="bullet">
///   <item>nothing held yet (a new row, or a row written before versions existed): apply;</item>
///   <item>both versioned: apply when incoming ≥ held — a tie is a redelivery or a republish of the same state, which
///   rewrites the same values;</item>
///   <item>an UNVERSIONED message (a publisher older than the field, e.g. during a rolling deploy): it applies only
///   while the copy is unversioned too; once a versioned message has been applied it counts as the oldest possible
///   message and is dropped.</item>
/// </list>
/// The stored version after an apply is <c>incoming ?? held</c>. Times are normalised to UTC whole microseconds first,
/// because <c>timestamptz</c> keeps microseconds while a Linux clock fills 100 ns ticks (engineering-gotchas): without
/// it a redelivered message would compare newer than its own stored copy.
/// </summary>
public static class ProjectionVersion
{
    /// <summary>The <c>AsOf</c> exactly as Postgres stores it: UTC, truncated to whole microseconds.</summary>
    public static DateTimeOffset? Normalize(DateTimeOffset? asOf) =>
        asOf is { } t ? new DateTimeOffset(t.UtcTicks - (t.UtcTicks % TimeSpan.TicksPerMicrosecond), TimeSpan.Zero) : null;

    /// <summary>True when a message stamped <paramref name="incoming"/> may overwrite a copy that holds <paramref name="held"/>.</summary>
    public static bool Accepts(DateTimeOffset? held, DateTimeOffset? incoming)
    {
        if (held is null)
        {
            return true;
        }

        return Normalize(incoming) is { } i && i >= Normalize(held)!.Value;
    }

    /// <summary>True when a message carrying <paramref name="incoming"/> may overwrite a copy that holds <paramref name="held"/>.</summary>
    public static bool Accepts(long? held, long? incoming) =>
        held is null || (incoming is { } i && i >= held.Value);

    /// <summary>The version a copy holds after applying a message stamped <paramref name="incoming"/>.</summary>
    public static DateTimeOffset? Next(DateTimeOffset? held, DateTimeOffset? incoming) => Normalize(incoming) ?? held;

    /// <summary>The version a copy holds after applying a message carrying <paramref name="incoming"/>.</summary>
    public static long? Next(long? held, long? incoming) => incoming ?? held;
}
