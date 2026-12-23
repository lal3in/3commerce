namespace ThreeCommerce.BuildingBlocks.Infrastructure.Streams;

/// <summary>
/// Bounded in-process retry for a stream handler before an event is dead-lettered (ADR-0034 amendment, audit F8).
/// <see cref="MaxAttempts"/> counts the first try; the delay doubles per retry from <see cref="BaseDelay"/>.
/// </summary>
public sealed record StreamRetryPolicy(int MaxAttempts = 3, TimeSpan? BaseDelay = null)
{
    public TimeSpan Delay => BaseDelay ?? TimeSpan.FromMilliseconds(200);

    public TimeSpan DelayBefore(int nextAttempt) => Delay * Math.Pow(2, Math.Max(0, nextAttempt - 2));
}
