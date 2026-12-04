using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.Ordering.Api.Endpoints;

/// <summary>
/// Whether a cart's lines may still be sold on a storefront, and at what catalogue price (ADR-0079). Shared by
/// <c>POST /checkout</c> and <c>GET /cart/summary</c> so the preview refuses exactly what checkout refuses.
/// </summary>
public static class CartSellability
{
    /// <summary>One line that cannot be sold, and why.</summary>
    public sealed record UnavailableLine(CartItem Item, ProductUnavailableReason Reason);

    /// <summary>The catalogue facts of a cart's products, loaded once.</summary>
    public sealed record Facts(
        IReadOnlyDictionary<Guid, ProductStatusCopy> Statuses,
        IReadOnlyList<ProductPublicationCopy> Publications,
        IReadOnlyDictionary<Guid, ProductCopy> Products,
        IReadOnlyDictionary<Guid, ProductVariantCopy> Variants);

    public static async Task<Facts> LoadAsync(OrderingDbContext db, IReadOnlyCollection<CartItem> items, Guid storefrontId, CancellationToken ct)
    {
        var productIds = items.Select(i => i.ProductId).Distinct().ToList();
        var variantIds = items.Where(i => IsRealVariant(i.VariantId)).Select(i => i.VariantId!.Value).Distinct().ToList();
        var statuses = await db.ProductStatusCopies.AsNoTracking()
            .Where(s => productIds.Contains(s.ProductId))
            .ToDictionaryAsync(s => s.ProductId, ct);
        var publications = await db.ProductPublicationCopies.AsNoTracking()
            .Where(p => productIds.Contains(p.ProductId) && p.StorefrontId == storefrontId)
            .ToListAsync(ct);
        // As entities (not projections) so EF applies the jsonb ShipRules converter (the copies are reused for ship rules).
        var products = await db.ProductCopies.AsNoTracking()
            .Where(p => productIds.Contains(p.ProductId))
            .ToDictionaryAsync(p => p.ProductId, ct);
        var variants = await db.ProductVariantCopies.AsNoTracking().Include(v => v.Prices)
            .Where(v => variantIds.Contains(v.VariantId))
            .ToDictionaryAsync(v => v.VariantId, ct);
        return new Facts(statuses, publications, products, variants);
    }

    /// <summary>
    /// Every line whose product is not sold on <paramref name="storefrontId"/> (<see cref="ProductSellability.Check"/>),
    /// or whose variant no longer exists on it — in cart order.
    /// </summary>
    public static List<UnavailableLine> Unavailable(IEnumerable<CartItem> items, Guid storefrontId, Facts facts)
    {
        var unavailable = new List<UnavailableLine>();
        foreach (var item in items)
        {
            var reason = ProductSellability.Check(facts.Statuses.GetValueOrDefault(item.ProductId), storefrontId, facts.Publications);
            if (reason == ProductUnavailableReason.None
                && IsRealVariant(item.VariantId)
                && (!facts.Variants.TryGetValue(item.VariantId!.Value, out var variant) || variant.ProductId != item.ProductId))
            {
                reason = ProductUnavailableReason.UnknownVariant;
            }

            if (reason != ProductUnavailableReason.None)
            {
                unavailable.Add(new UnavailableLine(item, reason));
            }
        }

        return unavailable;
    }

    /// <summary>
    /// The line's current catalogue price in ITS currency, or null when the tenant set none (audit F9): the variant's
    /// price in that currency, or — for a single-SKU product (no variant id) — the product's base price only when it is
    /// already in that currency. Never a price in another currency.
    /// </summary>
    public static long? CatalogPrice(CartItem item, Facts facts)
    {
        if (IsRealVariant(item.VariantId))
        {
            return facts.Variants.TryGetValue(item.VariantId!.Value, out var variant) ? variant.PriceInCurrency(item.Currency) : null;
        }

        return facts.Products.TryGetValue(item.ProductId, out var product)
            && string.Equals(product.Currency, item.Currency, StringComparison.OrdinalIgnoreCase)
                ? product.MinPriceMinor
                : null;
    }

    /// <summary>The 400 <see cref="CheckoutBlock.ProductUnavailable"/> refusal listing every unavailable line.</summary>
    public static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Refused(IReadOnlyList<UnavailableLine> lines) =>
        OrderingProblems.CheckoutRefused(
            CheckoutBlock.ProductUnavailable,
            ProductSellability.CheckoutMessage(lines.Select(l => (l.Item.Title, l.Reason))),
            new Dictionary<string, object?>
            {
                ["unavailableLines"] = lines.Select(l => new Dictionary<string, object?>
                {
                    ["productId"] = l.Item.ProductId,
                    ["variantId"] = l.Item.VariantId,
                    ["title"] = l.Item.Title,
                    ["reason"] = (int)l.Reason,
                }).ToList(),
            });

    /// <summary>The 400 <see cref="CheckoutBlock.NotPricedInCurrency"/> refusal listing every unpriced line.</summary>
    public static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult NotPriced(IReadOnlyList<CartItem> lines, string currency) =>
        OrderingProblems.CheckoutRefused(
            CheckoutBlock.NotPricedInCurrency,
            ProductSellability.NotPricedMessage(lines.Select(l => l.Title), currency),
            new Dictionary<string, object?>
            {
                ["unpricedLines"] = lines.Select(l => new Dictionary<string, object?>
                {
                    ["productId"] = l.ProductId,
                    ["variantId"] = l.VariantId,
                    ["title"] = l.Title,
                }).ToList(),
            });

    /// <summary>A real variant id — not absent and not the single-SKU product's synthetic empty variant.</summary>
    public static bool IsRealVariant(Guid? variantId) => variantId is { } id && id != Guid.Empty;
}
