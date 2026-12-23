using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Unit lane. ADR-0100 (audit E7): the one rule every versioned read model applies — keep the newer copy, ties apply, an
/// unversioned message applies only to an unversioned copy — and the microsecond normalisation that makes a redelivered
/// message equal to its own stored copy.
/// </summary>
public class ProjectionVersionTests
{
    private static readonly DateTimeOffset T = new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);

    [Fact]
    public void A_newer_or_equal_version_applies_an_older_one_does_not()
    {
        Assert.True(ProjectionVersion.Accepts(T, T.AddTicks(10)));
        Assert.True(ProjectionVersion.Accepts(T, T));
        Assert.False(ProjectionVersion.Accepts(T, T.AddTicks(-10)));

        Assert.True(ProjectionVersion.Accepts(5L, 6L));
        Assert.True(ProjectionVersion.Accepts(5L, 5L));
        Assert.False(ProjectionVersion.Accepts(5L, 4L));
    }

    [Fact]
    public void Anything_applies_to_a_copy_that_holds_no_version()
    {
        Assert.True(ProjectionVersion.Accepts(null, T));
        Assert.True(ProjectionVersion.Accepts((DateTimeOffset?)null, null));
        Assert.True(ProjectionVersion.Accepts(null, 1L));
        Assert.True(ProjectionVersion.Accepts((long?)null, null));
    }

    [Fact]
    public void An_unversioned_message_is_the_oldest_once_the_copy_holds_a_version()
    {
        Assert.False(ProjectionVersion.Accepts(T, null));
        Assert.False(ProjectionVersion.Accepts(1L, null));
        // ... and applying one where it is allowed never clears a held version.
        Assert.Equal(ProjectionVersion.Normalize(T), ProjectionVersion.Next(ProjectionVersion.Normalize(T), null));
        Assert.Equal(7L, ProjectionVersion.Next(7L, null));
    }

    [Fact]
    public void Times_are_compared_as_Postgres_stores_them_whole_microseconds_in_UTC()
    {
        var stored = ProjectionVersion.Normalize(T)!.Value;
        Assert.Equal(0, stored.Ticks % TimeSpan.TicksPerMicrosecond);
        Assert.Equal(TimeSpan.Zero, stored.Offset);
        Assert.True(T - stored < TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond));

        // The redelivery of a message whose AsOf carried 100 ns ticks equals its own stored (truncated) copy …
        Assert.True(ProjectionVersion.Accepts(stored, T));
        // … and a republish that read the stored value back is a tie, not older.
        Assert.True(ProjectionVersion.Accepts(T, stored));
        // The same instant in another offset is the same version.
        Assert.True(ProjectionVersion.Accepts(T, T.ToOffset(TimeSpan.FromHours(10))));
        Assert.Equal(stored, ProjectionVersion.Normalize(T.ToOffset(TimeSpan.FromHours(10))));
    }
}
