using ThreeCommerce.BuildingBlocks.Contracts.Catalog;

namespace ThreeCommerce.Ordering.Domain;

/// <summary>
/// Local copy of a Catalog product's sale status (ADR-0079), kept current from <see cref="ProductStatusChanged"/>.
/// A separate row from <see cref="ProductCopy"/> so the two events need not arrive in order. No row = the status is
/// unknown, and the product is not sold (fail closed).
/// </summary>
public class ProductStatusCopy
{
    public Guid ProductId { get; init; }
    public Guid TenantId { get; set; }
    public ProductSaleStatus Status { get; set; }

    /// <summary>When Catalog wrote the state held here — an older message never overwrites it.</summary>
    public DateTimeOffset AsOf { get; set; }

    /// <summary>
    /// Applies a status message unless it is older than the state held, or the product is already deleted
    /// (terminal: ids are never reused). Returns whether anything changed.
    /// </summary>
    public bool Apply(Guid tenantId, ProductSaleStatus status, DateTimeOffset asOf)
    {
        if (Status == ProductSaleStatus.Deleted || asOf < AsOf)
        {
            return false;
        }

        TenantId = tenantId;
        Status = status;
        AsOf = asOf;
        return true;
    }
}

/// <summary>
/// Local copy of whether a product is published on one storefront (ADR-0079), kept current from
/// <see cref="ProductPublicationChanged"/>. No row = not published there (fail closed).
/// </summary>
public class ProductPublicationCopy
{
    public Guid ProductId { get; init; }
    public Guid StorefrontId { get; init; }
    public Guid TenantId { get; set; }
    public bool Published { get; set; }

    /// <summary>When Catalog wrote the state held here — an older message never overwrites it.</summary>
    public DateTimeOffset AsOf { get; set; }

    /// <summary>Applies a publication message unless it is older than the state held. Returns whether anything changed.</summary>
    public bool Apply(Guid tenantId, bool published, DateTimeOffset asOf)
    {
        if (asOf < AsOf)
        {
            return false;
        }

        TenantId = tenantId;
        Published = published;
        AsOf = asOf;
        return true;
    }
}

/// <summary>Why a product cannot be sold (ADR-0079). Crosses HTTP as a NUMBER — append, never renumber.</summary>
public enum ProductUnavailableReason
{
    None = 0,

    /// <summary>The product is Inactive in Catalog — or its status has not reached Ordering yet (fail closed).</summary>
    Inactive = 1,

    /// <summary>The product was deleted from Catalog.</summary>
    Deleted = 2,

    /// <summary>The product is not published on this storefront.</summary>
    NotPublished = 3,

    /// <summary>The cart line's variant no longer exists on the product.</summary>
    UnknownVariant = 4,

    /// <summary>Neither an effective offer nor the catalogue prices the line in the cart's currency (audit F9).</summary>
    NotPricedInCurrency = 5,
}

/// <summary>
/// THE sellability rule Ordering applies at add-to-cart, in the cart preview and at checkout (ADR-0079), mirroring
/// Catalog's public visibility (AGENTS.md: only <c>Active</c> products are public; a storefront lists only what is
/// PUBLISHED to it): a product is sold on a storefront only when its status is Active and it is published there.
/// Every unknown fails closed.
/// </summary>
public static class ProductSellability
{
    /// <summary>
    /// Why the product cannot be sold, or <see cref="ProductUnavailableReason.None"/>. <paramref name="storefrontId"/>
    /// null = no storefront context (an add-to-cart from a host with no mapped store): only the status is checked, and
    /// checkout — which always has a storefront — checks the publication.
    /// </summary>
    public static ProductUnavailableReason Check(
        ProductStatusCopy? status, Guid? storefrontId, IEnumerable<ProductPublicationCopy> publications)
    {
        if (status?.Status == ProductSaleStatus.Deleted)
        {
            return ProductUnavailableReason.Deleted;
        }

        if (status?.Status != ProductSaleStatus.Active)
        {
            return ProductUnavailableReason.Inactive;
        }

        if (storefrontId is { } store
            && !publications.Any(p => p.ProductId == status.ProductId && p.StorefrontId == store && p.Published))
        {
            return ProductUnavailableReason.NotPublished;
        }

        return ProductUnavailableReason.None;
    }

    /// <summary>The cart refusal for <paramref name="reason"/> (add-to-cart).</summary>
    public static CartRefusal CartRefusalFor(ProductUnavailableReason reason) => reason switch
    {
        ProductUnavailableReason.Deleted => CartRefusal.ProductDeleted,
        ProductUnavailableReason.NotPublished => CartRefusal.ProductNotPublished,
        ProductUnavailableReason.UnknownVariant => CartRefusal.UnknownVariant,
        _ => CartRefusal.ProductInactive,
    };

    /// <summary>The shopper-facing sentence for one unavailable line.</summary>
    public static string Message(string title, ProductUnavailableReason reason) => reason switch
    {
        ProductUnavailableReason.Deleted => $"{title} is no longer sold.",
        ProductUnavailableReason.NotPublished => $"{title} is not sold on this store.",
        ProductUnavailableReason.UnknownVariant => $"The selected option of {title} is no longer sold.",
        ProductUnavailableReason.NotPricedInCurrency => $"{title} has no price in this store's currency.",
        _ => $"{title} is not currently for sale.",
    };

    /// <summary>The checkout refusal detail listing every unavailable line.</summary>
    public static string CheckoutMessage(IEnumerable<(string Title, ProductUnavailableReason Reason)> lines) =>
        string.Join(" ", lines.Select(l => Message(l.Title, l.Reason))) + " Remove it from your cart to check out.";

    /// <summary>The checkout refusal detail for lines with no price in the cart's currency (audit F9).</summary>
    public static string NotPricedMessage(IEnumerable<string> titles, string currency) =>
        string.Join(" ", titles.Select(t => $"{t} has no price in {currency.ToUpperInvariant()}."))
        + " Remove it from your cart to check out.";
}
