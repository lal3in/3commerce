using Microsoft.AspNetCore.Http;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;

namespace ThreeCommerce.IntegrationTests;

/// <summary>Audit E12 (ADR-0103): the keyset cursor round-trips every supported key type, rejects garbage as a 400, and the limit clamps.</summary>
public sealed class KeysetPagingTests
{
    [Fact]
    public void A_cursor_round_trips_each_key_type()
    {
        var id = Guid.CreateVersion7();
        var at = new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.Zero).AddTicks(1234567);
        Assert.Equal((at, id), KeysetPaging.Decode<DateTimeOffset>(KeysetPaging.Encode(at, id)));
        Assert.Equal((7, id), KeysetPaging.Decode<int>(KeysetPaging.Encode(7, id)));
        Assert.Equal((-9L, id), KeysetPaging.Decode<long>(KeysetPaging.Encode(-9L, id)));
        Assert.Equal(("a|b c", id), KeysetPaging.Decode<string>(KeysetPaging.Encode("a|b c", id))); // a '|' in the key survives
        Assert.Equal((id, id), KeysetPaging.Decode<Guid>(KeysetPaging.Encode(id, id)));
    }

    [Theory]
    [InlineData("not-a-cursor")]
    [InlineData("AAAA")]
    [InlineData("!!!")]
    public void A_malformed_cursor_is_a_400(string cursor)
    {
        var ex = Assert.Throws<BadHttpRequestException>(() => KeysetPaging.Decode<DateTimeOffset>(cursor));
        Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
    }

    [Theory]
    [InlineData(null, 50, 100, 50)]
    [InlineData(0, 50, 100, 1)]
    [InlineData(-5, 50, 100, 1)]
    [InlineData(100000, 50, 100, 100)]
    [InlineData(30, 50, 100, 30)]
    public void The_limit_clamps_into_range(int? requested, int def, int max, int expected) =>
        Assert.Equal(expected, KeysetPaging.ClampLimit(requested, def, max));

    [Fact]
    public void An_in_memory_slice_walks_the_sorted_rows_once()
    {
        var rows = Enumerable.Range(0, 7).Select(i => $"USD:acct-{i}").ToList();
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = KeysetPaging.Slice(rows, r => r, cursor, 3);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(3, pages);
        Assert.Equal(rows, seen);
    }
}
