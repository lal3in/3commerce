using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Web;

/// <summary>One keyset page: the rows plus the opaque cursor of the next page (null on the last page).</summary>
public sealed record KeysetPage<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>
/// The platform's list-paging contract (audit E12, ADR-0097): <c>?cursor=&amp;limit=</c>, keyset ("seek") rather
/// than offset, so every row is returned exactly once however the table changes between requests and a deep page
/// costs the same as the first. The response body stays what it always was (a JSON array); the cursor of the next
/// page travels in the <see cref="NextCursorHeader"/> response header, absent on the last page — so an existing
/// client that ignores it simply sees the first page, now bounded.
/// A cursor is only a position (sort key + id). It grants nothing: every page re-applies the caller's own
/// tenant/owner filter, so a cursor minted for one tenant cannot be used to read another's rows (ADR-0093).
/// </summary>
public static class KeysetPaging
{
    /// <summary>Response header carrying the next page's cursor; absent when there is no next page.</summary>
    public const string NextCursorHeader = "X-Next-Cursor";

    /// <summary>Clamps a requested page size into <c>[1, max]</c>; an omitted size is <paramref name="defaultLimit"/>.</summary>
    public static int ClampLimit(int? limit, int defaultLimit, int max) =>
        Math.Clamp(limit ?? defaultLimit, 1, max);

    /// <summary>Stamps <paramref name="page"/>'s next cursor (if any) on the response.</summary>
    public static void WriteNextCursor(HttpResponse response, string? nextCursor)
    {
        if (nextCursor is not null)
        {
            response.Headers[NextCursorHeader] = nextCursor;
        }
    }

    /// <summary>
    /// Reads one page of <paramref name="query"/> ordered by (<paramref name="key"/>, <paramref name="id"/>) —
    /// the id is the tie-breaker that makes the order total. Supported key types: string, int, long,
    /// DateTimeOffset, Guid. A malformed cursor is a 400.
    /// </summary>
    public static async Task<KeysetPage<T>> PageAsync<T, TKey>(
        this IQueryable<T> query,
        Expression<Func<T, TKey>> key,
        Expression<Func<T, Guid>> id,
        bool descending,
        string? cursor,
        int limit,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(cursor))
        {
            var (k, cid) = Decode<TKey>(cursor);
            query = query.Where(After(key, id, k, cid, descending));
        }

        var ordered = descending
            ? query.OrderByDescending(key).ThenByDescending(id)
            : query.OrderBy(key).ThenBy(id);
        var rows = await ordered.Take(limit + 1).ToListAsync(ct);
        if (rows.Count <= limit)
        {
            return new KeysetPage<T>(rows, null);
        }

        rows.RemoveAt(limit);
        var last = rows[^1];
        return new KeysetPage<T>(rows, Encode(key.Compile()(last), id.Compile()(last)));
    }

    /// <summary>
    /// Pages an already-materialised, already-sorted sequence by a string key — for aggregates that are grouped in
    /// the database but are small enough per tenant to slice in memory (account balances).
    /// </summary>
    public static KeysetPage<T> Slice<T>(IReadOnlyList<T> sorted, Func<T, string> key, string? cursor, int limit)
    {
        var start = 0;
        if (!string.IsNullOrEmpty(cursor))
        {
            var (k, _) = Decode<string>(cursor);
            start = sorted.Count;
            for (var i = 0; i < sorted.Count; i++)
            {
                if (string.CompareOrdinal(key(sorted[i]), k) > 0)
                {
                    start = i;
                    break;
                }
            }
        }

        var items = sorted.Skip(start).Take(limit).ToList();
        var more = start + items.Count < sorted.Count;
        return new KeysetPage<T>(items, more && items.Count > 0 ? Encode(key(items[^1]), Guid.Empty) : null);
    }

    public static string Encode<TKey>(TKey key, Guid id)
    {
        var text = key switch
        {
            DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => key?.ToString() ?? string.Empty,
        };
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{text}|{id}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static (TKey Key, Guid Id) Decode<TKey>(string cursor)
    {
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            var cut = text.LastIndexOf('|');
            var raw = text[..cut];
            var id = Guid.Parse(text[(cut + 1)..]);
            object value = typeof(TKey) switch
            {
                var t when t == typeof(DateTimeOffset) => DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture),
                var t when t == typeof(int) => int.Parse(raw, CultureInfo.InvariantCulture),
                var t when t == typeof(long) => long.Parse(raw, CultureInfo.InvariantCulture),
                var t when t == typeof(Guid) => Guid.Parse(raw),
                var t when t == typeof(string) => raw,
                _ => throw new NotSupportedException($"Keyset key type {typeof(TKey)} is not supported."),
            };
            return ((TKey)value, id);
        }
        catch (NotSupportedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            throw new BadHttpRequestException("The cursor is not valid.", StatusCodes.Status400BadRequest, ex);
        }
    }

    // key < k OR (key = k AND id < cid)   (descending; mirrored for ascending)
    private static Expression<Func<T, bool>> After<T, TKey>(
        Expression<Func<T, TKey>> key, Expression<Func<T, Guid>> id, TKey k, Guid cid, bool descending)
    {
        var p = key.Parameters[0];
        var idBody = new ParameterReplacer(id.Parameters[0], p).Visit(id.Body);
        var kc = Parameter(k);
        var ic = Parameter(cid);
        var beyondKey = Compare(key.Body, kc, descending);
        var sameKey = Expression.Equal(key.Body, kc);
        var beyondId = Compare(idBody, ic, descending);
        return Expression.Lambda<Func<T, bool>>(
            Expression.OrElse(beyondKey, Expression.AndAlso(sameKey, beyondId)), p);
    }

    // A closure member, so EF sends the value as a SQL parameter (one cached plan) rather than a literal.
    private static Expression Parameter<TV>(TV value) =>
        Expression.Property(Expression.Constant(new Box<TV>(value)), nameof(Box<TV>.Value));

    private static Expression Compare(Expression left, Expression right, bool less)
    {
        var type = left.Type;
        if (type == typeof(string) || type == typeof(Guid))
        {
            var compareTo = type.GetMethod("CompareTo", [type])!;
            var call = Expression.Call(left, compareTo, right);
            var zero = Expression.Constant(0);
            return less ? Expression.LessThan(call, zero) : Expression.GreaterThan(call, zero);
        }

        return less ? Expression.LessThan(left, right) : Expression.GreaterThan(left, right);
    }

    private sealed record Box<TV>(TV Value);

    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
