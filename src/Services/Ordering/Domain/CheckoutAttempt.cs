using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Contracts.Tax;

namespace ThreeCommerce.Ordering.Domain;

public enum CheckoutAttemptStatus
{
    AwaitingPayment = 1,
    Confirmed = 2,
    Cancelled = 3,
}

public class CheckoutAttempt
{
    public Guid Id { get; init; }
    public Guid? UserId { get; init; }
    public Guid TenantId { get; init; }
    public Guid StorefrontId { get; init; }
    public required string Email { get; init; }
    public CheckoutAttemptStatus Status { get; set; } = CheckoutAttemptStatus.AwaitingPayment;
    public long NetMinor { get; init; }
    public long ShippingMinor { get; init; }
    public long TaxMinor { get; init; }

    /// <summary>
    /// The shipping line's tax facts (ADR-0063 P1). <c>Σ line TaxMinor + ShippingTaxMinor == TaxMinor</c> on every
    /// attempt written since P1; the NotRecorded/0 defaults mark an attempt written before it.
    /// </summary>
    public TaxCategory ShippingTaxCategory { get; init; }
    public int ShippingTaxRateBps { get; init; }
    public long ShippingTaxableBaseMinor { get; init; }
    public long ShippingTaxMinor { get; init; }
    public TaxExemptionReason ShippingExemptionReason { get; init; }

    /// <summary>The scheme the sale was taxed under (always Domestic today; NotRecorded before ADR-0063 P1).</summary>
    public TaxScheme TaxScheme { get; init; }

    /// <summary>Whether the prices CONTAINED the tax (inclusive regime, ADR-0038) or had it added (exclusive).</summary>
    public bool TaxInclusive { get; init; }

    /// <summary>
    /// ADR-0063 P1b: the storefront's tax jurisdiction the sale was taxed under (<c>CC</c> / <c>CC-RRR</c>, P2), or
    /// <c>""</c> when none was configured (and on rows written before P1b).
    /// </summary>
    public string TaxJurisdiction { get; init; } = string.Empty;

    /// <summary>
    /// ADR-0063 P1b: the country the tax strategy treated as the place of supply — the ship-to country unless the
    /// caller passed another destination; <c>""</c> on rows written before P1b. Since the per-line destination
    /// (ADR-0063 § 16) it is the SALE's destination: the one every line shares, or — when the lines go to different
    /// countries — the cart's (the goods' and the shipping's); each line records its own.
    /// </summary>
    public string TaxDestinationCountry { get; init; } = string.Empty;

    public long DiscountMinor { get; init; }

    /// <summary>The promotion share of <see cref="DiscountMinor"/> (ADR-0051); the remainder is the
    /// storefront-wide discount, which is a store setting rather than a promotion.</summary>
    public long PromotionDiscountMinor { get; init; }

    /// <summary>Comma-joined ids of every promotion that applied, or null when none did — the audit trail
    /// for why this charge was what it was. Combinable promotions stack, so there may be several.</summary>
    public string? AppliedPromotionIds { get; init; }

    /// <summary>
    /// The NAMES of those promotions as they read at the moment of sale, comma-joined and index-aligned
    /// with <see cref="AppliedPromotionIds"/>. An id alone stops explaining a historical charge the moment
    /// the promotion is renamed, re-aimed or deleted — and a deleted promotion leaves an order nobody can
    /// account for at all. Null for an order with no promotion.
    /// </summary>
    public string? AppliedPromotionNames { get; init; }

    /// <summary>Whether a promotion zeroed the shipping charge on this attempt.</summary>
    public bool FreeShippingApplied { get; init; }

    /// <summary>The coupon code the shopper redeemed (canonical UPPERCASE), or null when none was used
    /// (ADR-0052). Snapshotted so a past checkout can be explained — and supported — without re-running the
    /// evaluator or joining the redemption table.</summary>
    public string? CouponCode { get; init; }

    public long GrossMinor { get; init; }
    public required string Currency { get; init; }
    /// <summary>
    /// The PSP intent this attempt is paid through. Empty from the moment the attempt is persisted until Payments answers
    /// the authorization (ADR-0074: the attempt, its saga and the cart clear commit BEFORE any money can move), then set
    /// by checkout — or by the shopper's retry, which re-attaches to the same intent.
    /// </summary>
    public string PaymentIntentId { get; set; } = string.Empty;

    /// <summary>
    /// The shopper's <c>Idempotency-Key</c> for this checkout (ADR-0074), or null when the client sent none. Unique per
    /// <see cref="CartId"/>: a retry with the same key re-attaches to this attempt — same order id, same payment key, same
    /// PSP intent — instead of starting a second checkout that would charge again.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The cart this attempt checked out (the key's owner: a member's cart, or a guest's cookie cart). Null on rows written before ADR-0074.</summary>
    public Guid? CartId { get; init; }

    /// <summary>
    /// The exact <c>AuthorizePayment</c> this attempt asks Payments for, as JSON (ADR-0074). A retry re-sends it verbatim,
    /// so the PSP sees identical parameters under the same idempotency key. Null on rows written before ADR-0074.
    /// </summary>
    public string? AuthorizePaymentJson { get; init; }
    public string PaymentOption { get; init; } = "CreditCard";
    public string? PaymentInstrumentSummary { get; init; }
    public string PaymentProvider { get; init; } = "Stripe";
    public string? CampaignRef { get; init; }
    public required string ShipName { get; init; }
    public required string ShipLine1 { get; init; }
    public required string ShipCity { get; init; }
    public string? ShipRegion { get; init; }
    public required string ShipPostcode { get; init; }
    public required string ShipCountry { get; init; }

    /// <summary>
    /// The bill-to address (ADR-0063 P3, Art. 226(5)) — the address the invoice is made out to. Every attempt
    /// written since P3 has one (the ship-to address when the shopper gave no separate billing address); null on an
    /// attempt written before P3 (no backfill — ADR-0063 D18).
    /// </summary>
    public string? BillName { get; init; }
    public string? BillLine1 { get; init; }
    public string? BillCity { get; init; }
    public string? BillRegion { get; init; }
    public string? BillPostcode { get; init; }
    public string? BillCountry { get; init; }

    /// <summary>
    /// The optional business-purchase block (ADR-0063 P3, § 8): the buying company and its tax registration,
    /// normalized per <see cref="TaxIdScheme"/>. Null when the shopper bought as a
    /// consumer. Captured for the invoice only — it never changed the amount charged (no reverse charge, § 12 D5).
    /// </summary>
    public string? BuyerCompanyName { get; init; }
    public string? BuyerTaxId { get; init; }
    public TaxIdScheme? BuyerTaxIdScheme { get; init; }
    public string? BuyerTaxIdJurisdiction { get; init; }

    /// <summary>The shopper chose to collect at the fulfilling supplier's warehouse (zero shipping, no carrier).</summary>
    public bool CollectAtWarehouse { get; init; }
    public string? WarehouseName { get; init; }
    public string? WarehouseLine1 { get; init; }
    public string? WarehouseCity { get; init; }
    public string? WarehousePostcode { get; init; }
    public string? WarehouseCountry { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
    public List<CheckoutAttemptLine> Lines { get; init; } = [];

    public Order ToOrder(long orderNumber, DateTimeOffset now)
    {
        if (Status != CheckoutAttemptStatus.AwaitingPayment)
        {
            throw new OrderingRuleException("Only awaiting-payment checkout attempts can become orders.");
        }

        return new Order
        {
            Id = Id,
            PublicOrderNumber = orderNumber,
            TenantId = TenantId,
            StorefrontId = StorefrontId,
            UserId = UserId,
            Email = Email,
            Status = OrderStatus.Confirmed,
            NetMinor = NetMinor,
            ShippingMinor = ShippingMinor,
            TaxMinor = TaxMinor,
            ShippingTaxCategory = ShippingTaxCategory,
            ShippingTaxRateBps = ShippingTaxRateBps,
            ShippingTaxableBaseMinor = ShippingTaxableBaseMinor,
            ShippingTaxMinor = ShippingTaxMinor,
            ShippingExemptionReason = ShippingExemptionReason,
            TaxScheme = TaxScheme,
            TaxInclusive = TaxInclusive,
            TaxJurisdiction = TaxJurisdiction,
            TaxDestinationCountry = TaxDestinationCountry,
            DiscountMinor = DiscountMinor,
            PromotionDiscountMinor = PromotionDiscountMinor,
            AppliedPromotionIds = AppliedPromotionIds,
            AppliedPromotionNames = AppliedPromotionNames,
            FreeShippingApplied = FreeShippingApplied,
            CouponCode = CouponCode,
            GrossMinor = GrossMinor,
            Currency = Currency,
            PaymentIntentId = PaymentIntentId,
            PaymentOption = PaymentOption,
            PaymentInstrumentSummary = PaymentInstrumentSummary,
            PaymentProvider = PaymentProvider,
            ShipName = ShipName,
            ShipLine1 = ShipLine1,
            ShipCity = ShipCity,
            ShipRegion = ShipRegion,
            ShipPostcode = ShipPostcode,
            ShipCountry = ShipCountry,
            BillName = BillName,
            BillLine1 = BillLine1,
            BillCity = BillCity,
            BillRegion = BillRegion,
            BillPostcode = BillPostcode,
            BillCountry = BillCountry,
            BuyerCompanyName = BuyerCompanyName,
            BuyerTaxId = BuyerTaxId,
            BuyerTaxIdScheme = BuyerTaxIdScheme,
            BuyerTaxIdJurisdiction = BuyerTaxIdJurisdiction,
            CollectAtWarehouse = CollectAtWarehouse,
            WarehouseName = WarehouseName,
            WarehouseLine1 = WarehouseLine1,
            WarehouseCity = WarehouseCity,
            WarehousePostcode = WarehousePostcode,
            WarehouseCountry = WarehouseCountry,
            // At stored precision: OrderConfirmed.CapturedAt is this time, published from the in-memory order AND
            // rebuilt from the row by the backfill (ADR-0060) — the two must be the same instant (StoredTime).
            CreatedAt = StoredTime.Of(now),
            Lines = Lines.Select(l => new OrderLine
            {
                Id = Guid.CreateVersion7(),
                OrderId = Id,
                ProductId = l.ProductId,
                VariantId = l.VariantId,
                VariantSku = l.VariantSku,
                Title = l.Title,
                UnitPriceMinor = l.UnitPriceMinor,
                DiscountMinor = l.DiscountMinor,
                RenewalDiscountMinor = l.RenewalDiscountMinor,
                Quantity = l.Quantity,
                FulfilmentType = l.FulfilmentType,
                SupplierId = l.SupplierId,
                BillingMode = l.BillingMode,
                BillingPeriod = l.BillingPeriod,
                SupplierUnitCostMinor = l.SupplierUnitCostMinor,
                TaxCategory = l.TaxCategory,
                TaxRateBps = l.TaxRateBps,
                TaxableBaseMinor = l.TaxableBaseMinor,
                TaxMinor = l.TaxMinor,
                ExemptionReason = l.ExemptionReason,
                TaxDestinationCountry = l.TaxDestinationCountry,
            }).ToList(),
        };
    }
}

public class CheckoutAttemptLine
{
    public Guid Id { get; init; }
    public Guid CheckoutAttemptId { get; init; }
    public Guid ProductId { get; init; }
    public Guid? VariantId { get; init; }
    public string? VariantSku { get; init; }
    public required string Title { get; init; }
    public long UnitPriceMinor { get; init; }
    public long DiscountMinor { get; init; }

    /// <summary>
    /// The part of <see cref="DiscountMinor"/> that rides this line's RENEWALS when it is a subscription
    /// (ADR-0057) — 0 for an introductory promotion, for the storefront-wide discount, and for every
    /// one-time line. A renewal is charged <c>UnitPriceMinor − this</c>.
    /// </summary>
    public long RenewalDiscountMinor { get; init; }

    public int Quantity { get; init; }
    public FulfilmentType FulfilmentType { get; init; } = FulfilmentType.Unassigned;
    public Guid? SupplierId { get; init; }
    public BillingMode BillingMode { get; init; } = BillingMode.OneTime;
    public BillingPeriod BillingPeriod { get; init; } = BillingPeriod.Once;

    /// <summary>
    /// Per-unit supplier cost (COGS) of the SAME offer that set <see cref="SupplierId"/>,
    /// <see cref="FulfilmentType"/>, <see cref="BillingMode"/> and — when an offer set it — the line's price
    /// (<c>OfferResolution.ResolveLineOffer</c>), in the order's currency by construction. Snapshotted here so the cost accrued at confirmation can
    /// never come from a different offer than the supplier the line was sold with. 0 = no supply offer / unknown.
    /// </summary>
    public long SupplierUnitCostMinor { get; init; }

    /// <summary>
    /// The line's tax facts (ADR-0063 P1), from the checkout's <see cref="ITaxStrategy"/>: its category, the rate
    /// applied, the base (always NET of the tax — see <see cref="LineTax.TaxableBaseMinor"/>), its share of the
    /// order's tax (largest remainder) and why it is exempt, if it is. NotRecorded/0 on a pre-P1 attempt.
    /// </summary>
    public TaxCategory TaxCategory { get; init; }
    public int TaxRateBps { get; init; }
    public long TaxableBaseMinor { get; init; }
    public long TaxMinor { get; init; }
    public TaxExemptionReason ExemptionReason { get; init; }

    /// <summary>
    /// Where this line was supplied for tax (ADR-0063 § 16, per-line destination; <see cref="PlaceOfSupply"/>): the
    /// ship-to country for goods, the bill-to country for an electronically supplied service on an EU storefront.
    /// <c>""</c> on a line written before it was recorded — read the attempt's <see cref="CheckoutAttempt.TaxDestinationCountry"/>.
    /// </summary>
    public string TaxDestinationCountry { get; init; } = string.Empty;
}

/// <summary>
/// A storefront's order-number counter: <see cref="NextNumber"/> is the number the next order gets.
/// It is advanced only by Infrastructure's <c>OrderNumberAllocator</c>, in one atomic statement outside the
/// confirming transaction — never read-then-incremented through EF, which collided (40001/23505) when two
/// orders of one storefront confirmed together. Numbers can therefore have gaps (a confirmation that rolls
/// back burns its number); they are order references, not tax-invoice numbers.
/// </summary>
public class OrderNumberSequence
{
    /// <summary>A storefront's first order number.</summary>
    public const long FirstNumber = 1000;

    public Guid StorefrontId { get; init; }
    public long NextNumber { get; set; } = FirstNumber;
}

public sealed class OrderingRuleException(string message) : Exception(message);
