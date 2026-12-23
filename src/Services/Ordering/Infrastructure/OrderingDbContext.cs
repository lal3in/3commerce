using System.Text.Json;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure.Sagas;

namespace ThreeCommerce.Ordering.Infrastructure;

public class OrderingDbContext(DbContextOptions<OrderingDbContext> options) : DbContext(options)
{
    public DbSet<ProductCopy> ProductCopies => Set<ProductCopy>();
    public DbSet<ProductStatusCopy> ProductStatusCopies => Set<ProductStatusCopy>();
    public DbSet<ProductPublicationCopy> ProductPublicationCopies => Set<ProductPublicationCopy>();
    public DbSet<ProductVariantCopy> ProductVariantCopies => Set<ProductVariantCopy>();
    public DbSet<ProductVariantCopyPrice> ProductVariantCopyPrices => Set<ProductVariantCopyPrice>();
    public DbSet<StorefrontTaxCopy> StorefrontTaxCopies => Set<StorefrontTaxCopy>();
    public DbSet<Cart> Carts => Set<Cart>();
    public DbSet<CartItem> CartItems => Set<CartItem>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> OrderLines => Set<OrderLine>();
    public DbSet<CheckoutAttempt> CheckoutAttempts => Set<CheckoutAttempt>();
    public DbSet<CheckoutAttemptLine> CheckoutAttemptLines => Set<CheckoutAttemptLine>();
    public DbSet<OrderNumberSequence> OrderNumberSequences => Set<OrderNumberSequence>();
    public DbSet<CheckoutState> CheckoutStates => Set<CheckoutState>();
    public DbSet<OfferCopy> OfferCopies => Set<OfferCopy>();
    public DbSet<PromotionCopy> PromotionCopies => Set<PromotionCopy>();
    public DbSet<PromotionRedemption> PromotionRedemptions => Set<PromotionRedemption>();
    public DbSet<ProductTypeShippingPolicyCopy> ProductTypeShippingPolicyCopies => Set<ProductTypeShippingPolicyCopy>();
    public DbSet<VerifiedCustomerCopy> VerifiedCustomerCopies => Set<VerifiedCustomerCopy>();
    public DbSet<SupplierApprovalCopy> SupplierApprovalCopies => Set<SupplierApprovalCopy>();
    public DbSet<SupplierWarehouseCopy> SupplierWarehouseCopies => Set<SupplierWarehouseCopy>();
    public DbSet<EuDistanceSale> EuDistanceSales => Set<EuDistanceSale>();

    /// <summary>
    /// The ADR-0063 P3 bill-to + business-purchase columns, shared by <see cref="CheckoutAttempt"/> and
    /// <see cref="Order"/> (the attempt's values are copied verbatim by <c>ToOrder</c>). Bounded columns are bounded
    /// in <see cref="BuyerIdentity"/> too, so an oversize value is a 400, never a DB error.
    /// </summary>
    private static void ConfigureBuyerIdentity<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> entity)
        where T : class
    {
        entity.Property<string?>("BillCountry").HasMaxLength(2);
        entity.Property<string?>("BuyerCompanyName").HasMaxLength(BuyerIdentity.CompanyNameMaxLength);
        entity.Property<string?>("BuyerTaxId").HasMaxLength(BuyerIdentity.TaxIdMaxLength);
        entity.Property<string?>("BuyerTaxIdJurisdiction").HasMaxLength(10);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.HasDefaultSchema("ordering");

        modelBuilder.Entity<OfferCopy>(offer =>
        {
            offer.HasKey(o => o.OfferId);
            offer.Property(o => o.FulfilmentType).HasConversion<string>().HasMaxLength(24);
            offer.Property(o => o.Currency).HasMaxLength(3);
            // ProductType stays int-backed (not string): a new column defaults existing rows to 0
            // ("unknown"), which checkout treats as a fulfilment-type decision until the offer is
            // re-projected — never mis-typing a legacy copy as Physical.
            offer.HasIndex(o => new { o.TenantId, o.ProductId, o.VariantId });
        });

        // Threshold promotions (ADR-0051). The covering index matters: checkout and every /cart/summary
        // call load the tenant's active promotions for the line's storefront (or all-storefront).
        modelBuilder.Entity<PromotionCopy>(promotion =>
        {
            promotion.HasKey(p => p.PromotionId);
            promotion.Property(p => p.Currency).HasMaxLength(3);
            promotion.Property(p => p.Name).HasMaxLength(120);
            promotion.Property(p => p.Scope).HasConversion<string>().HasMaxLength(16);
            promotion.Property(p => p.Code).HasMaxLength(40);
            promotion.HasIndex(p => new { p.TenantId, p.StorefrontId, p.Active });
            // Coupon lookup (ADR-0052): checkout and /cart/summary resolve the entered code to at most one
            // promotion per tenant. Not unique here — a read model must accept whatever Catalog projects
            // (Catalog owns the uniqueness rule), or a mis-projection would poison the consumer.
            promotion.HasIndex(p => new { p.TenantId, p.Code });
        });

        // Coupon redemptions (ADR-0052): Ordering-owned, reserved at checkout and confirmed/released by
        // the saga's terminal transitions.
        modelBuilder.Entity<PromotionRedemption>(redemption =>
        {
            redemption.HasKey(r => r.Id);
            redemption.Property(r => r.CustomerKey).HasMaxLength(340);
            redemption.Property(r => r.Code).HasMaxLength(40);
            redemption.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
            // Idempotency: one redemption per (promotion, order), whatever a retried checkout or a
            // redelivered message tries. This unique index — not application logic — is the guarantee.
            redemption.HasIndex(r => new { r.PromotionId, r.OrderId }).IsUnique();
            // The per-customer limit's count query.
            redemption.HasIndex(r => new { r.PromotionId, r.CustomerKey });
            // Confirm/release address a redemption by the order alone (the saga knows nothing else).
            redemption.HasIndex(r => r.OrderId);
        });

        modelBuilder.Entity<ProductTypeShippingPolicyCopy>(policy =>
        {
            policy.HasKey(p => p.TenantId);
            policy.Property(p => p.RequiresShippingTypes).HasMaxLength(200);
        });

        modelBuilder.Entity<ProductCopy>(product =>
        {
            product.HasKey(p => p.ProductId);
            product.HasIndex(p => p.Slug);
            product.HasMany(p => p.Variants).WithOne().HasForeignKey(v => v.ProductId);
            // Per-country ship rules as jsonb; List<record> needs an explicit ValueComparer (mirrors Catalog).
            product.Property(p => p.ShipRules)
                .HasColumnType("jsonb")
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<List<ProductShipRule>>(v, (JsonSerializerOptions?)null) ?? new(),
                    new ValueComparer<List<ProductShipRule>>(
                        (a, b) => a!.SequenceEqual(b!),
                        v => v.Aggregate(0, (h, r) => HashCode.Combine(h, r.GetHashCode())),
                        v => v.ToList()))
                .HasDefaultValueSql("'[]'::jsonb");
        });

        modelBuilder.Entity<ProductVariantCopy>(variant =>
        {
            variant.HasKey(v => v.VariantId);
            variant.HasIndex(v => new { v.ProductId, v.Sku });
            variant.Property(v => v.Currency).HasMaxLength(3);
            variant.HasMany(v => v.Prices).WithOne().HasForeignKey(p => p.VariantId);
        });

        modelBuilder.Entity<ProductVariantCopyPrice>(price =>
        {
            price.HasKey(p => p.Id);
            price.Property(p => p.Currency).HasMaxLength(3);
            price.HasIndex(p => new { p.VariantId, p.Currency }).IsUnique();
        });

        modelBuilder.Entity<StorefrontTaxCopy>(tax =>
        {
            tax.HasKey(t => t.StorefrontId);
            tax.Property(t => t.Currency).HasMaxLength(3);
            tax.Property(t => t.ShipToCountries)
                .HasConversion(
                    v => string.Join(',', v),
                    v => v.Length == 0 ? new List<string>() : v.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(),
                    new ValueComparer<List<string>>(
                        (a, b) => a!.SequenceEqual(b!),
                        v => v.Aggregate(0, (h, s) => HashCode.Combine(h, s.GetHashCode(StringComparison.Ordinal))),
                        v => v.ToList()))
                .HasMaxLength(1000);
            // ADR-0063 P2 projection; '' = not configured (also what pre-P2 rows get).
            tax.Property(t => t.TaxJurisdiction).HasMaxLength(6).HasDefaultValue(string.Empty);
            tax.Property(t => t.SellerEstablishmentKey).HasMaxLength(40).HasDefaultValue(string.Empty);
            // ADR-0083: visibility as its number; rows from before the column are Private (fail closed — migration default)
            // until Catalog re-publishes the store's config (republish-facts).
            tax.Property(t => t.AccessVersion).HasMaxLength(64);
            tax.HasIndex(t => new { t.Currency, t.IsLive });
        });

        modelBuilder.Entity<Cart>(c =>
        {
            c.HasIndex(x => x.CartKey);
            c.HasIndex(x => x.UserId);
            c.HasMany(x => x.Items).WithOne().HasForeignKey(i => i.CartId);
            c.Navigation(x => x.Items).AutoInclude();
        });

        modelBuilder.Entity<Order>(o =>
        {
            o.Property(x => x.Currency).HasMaxLength(3);
            o.Property(x => x.PaymentOption).HasMaxLength(40);
            o.Property(x => x.PaymentInstrumentSummary).HasMaxLength(120);
            o.Property(x => x.PaymentProvider).HasMaxLength(40);
            // Comma-joined promotion ids (ADR-0051): a handful of GUIDs at most, bounded so the column
            // can't grow unbounded on a pathological cart.
            o.Property(x => x.AppliedPromotionIds).HasMaxLength(400);
            o.Property(x => x.CouponCode).HasMaxLength(40);
            // ADR-0063 P1b facts; '' on orders placed before it.
            o.Property(x => x.TaxJurisdiction).HasMaxLength(6).HasDefaultValue(string.Empty);
            o.Property(x => x.TaxDestinationCountry).HasMaxLength(2).HasDefaultValue(string.Empty);
            ConfigureBuyerIdentity(o);
            o.HasIndex(x => new { x.StorefrontId, x.PublicOrderNumber }).IsUnique();
            // Audit E12 (ADR-0103): the customer order list (UserId, newest first), the guest-order attach (a
            // case-insensitive email match over orders nobody owns yet) and the admin list (tenant, newest first)
            // were all sequential scans of ordering.Orders.
            o.HasIndex(x => new { x.UserId, x.CreatedAt, x.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("IX_Orders_UserId_CreatedAt");
            o.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("IX_Orders_TenantId_CreatedAt");
            // xmin as the concurrency token (Npgsql maps a uint row version to the system column; nothing is
            // added to the table). Every EF UPDATE of an order then checks it — see Order.Version.
            o.Property(x => x.Version).IsRowVersion();
            o.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.OrderId);
        });

        modelBuilder.Entity<CheckoutAttempt>(attempt =>
        {
            attempt.Property(x => x.AppliedPromotionIds).HasMaxLength(400);
            attempt.Property(x => x.CouponCode).HasMaxLength(40);
            attempt.Property(x => x.Currency).HasMaxLength(3);
            attempt.Property(x => x.PaymentIntentId).HasMaxLength(200);
            attempt.Property(x => x.PaymentOption).HasMaxLength(40);
            attempt.Property(x => x.PaymentInstrumentSummary).HasMaxLength(120);
            attempt.Property(x => x.PaymentProvider).HasMaxLength(40);
            attempt.Property(x => x.CampaignRef).HasMaxLength(120);
            attempt.Property(x => x.TaxJurisdiction).HasMaxLength(6).HasDefaultValue(string.Empty);
            attempt.Property(x => x.TaxDestinationCountry).HasMaxLength(2).HasDefaultValue(string.Empty);
            ConfigureBuyerIdentity(attempt);
            attempt.HasIndex(x => new { x.StorefrontId, x.Status });
            // The expiry sweep counts AwaitingPayment attempts left without a saga (ADR-0073).
            attempt.HasIndex(x => new { x.Status, x.CreatedAt });
            // ADR-0074: one checkout per (cart, Idempotency-Key) — a retry or a concurrent double submit with the same key
            // finds this row and re-attaches instead of charging a second time.
            attempt.Property(x => x.IdempotencyKey).HasMaxLength(CheckoutIdempotency.MaxKeyLength);
            attempt.HasIndex(x => new { x.CartId, x.IdempotencyKey }).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL");
            attempt.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.CheckoutAttemptId);
        });

        // ADR-0063 § 16 per-line destination; '' on lines written before it (read the order's destination then).
        modelBuilder.Entity<OrderLine>(line =>
            line.Property(x => x.TaxDestinationCountry).HasMaxLength(2).HasDefaultValue(string.Empty));
        modelBuilder.Entity<CheckoutAttemptLine>(line =>
            line.Property(x => x.TaxDestinationCountry).HasMaxLength(2).HasDefaultValue(string.Empty));

        modelBuilder.Entity<OrderNumberSequence>(sequence =>
        {
            sequence.HasKey(x => x.StorefrontId);
        });

        // ADR-0063 P1b: one row per confirmed intra-EU distance sale; the threshold's running total is the Σ per
        // (tenant, year, currency), which this index serves without touching the rows' other columns.
        // A sale split across destinations (ADR-0063 § 16, per-line destination) has one row per destination.
        modelBuilder.Entity<EuDistanceSale>(sale =>
        {
            // A settled renewal counts too (ADR-0063 § 16, OSS threshold crossing): one row per (order, destination,
            // supply) — "" for the checkout sale, the renewal's ledger reference for each renewed period.
            sale.HasKey(x => new { x.OrderId, x.DestinationCountry, x.SourceReference });
            sale.Property(x => x.SourceReference).HasMaxLength(200);
            sale.Property(x => x.HomeCountry).HasMaxLength(2);
            sale.Property(x => x.DestinationCountry).HasMaxLength(2);
            sale.Property(x => x.Currency).HasMaxLength(3);
            sale.HasIndex(x => new { x.TenantId, x.Year, x.Currency }).IncludeProperties(x => x.NetMinor);
        });

        modelBuilder.Entity<VerifiedCustomerCopy>(copy =>
        {
            copy.HasKey(x => x.Email);
            copy.Property(x => x.Email).HasMaxLength(320);
        });

        // Product sellability (ADR-0079): status per product, publication per (product, storefront). Status is int-backed
        // (ProductSaleStatus crosses the bus as a number).
        modelBuilder.Entity<ProductStatusCopy>(status =>
        {
            status.HasKey(x => x.ProductId);
        });

        modelBuilder.Entity<ProductPublicationCopy>(publication =>
        {
            publication.HasKey(x => new { x.ProductId, x.StorefrontId });
        });

        modelBuilder.Entity<SupplierApprovalCopy>(approval =>
        {
            approval.HasKey(x => x.SupplierId);
        });

        modelBuilder.Entity<SupplierWarehouseCopy>(warehouse =>
        {
            warehouse.HasKey(x => x.SupplierId);
            warehouse.Property(x => x.Name).HasMaxLength(200);
            warehouse.Property(x => x.Line1).HasMaxLength(200);
            warehouse.Property(x => x.Line2).HasMaxLength(200);
            warehouse.Property(x => x.City).HasMaxLength(200);
            warehouse.Property(x => x.Region).HasMaxLength(200);
            warehouse.Property(x => x.Postcode).HasMaxLength(200);
            warehouse.Property(x => x.CountryCode).HasMaxLength(2);
        });

        // Saga state persistence (MassTransit EF saga repository).
        modelBuilder.Entity<CheckoutState>(s =>
        {
            s.HasKey(x => x.CorrelationId);
            s.Property(x => x.CurrentState).HasMaxLength(64);
            // The checkout-expiry sweep's lookup (ADR-0073): AwaitingPayment sagas past their deadline.
            s.HasIndex(x => new { x.CurrentState, x.ExpiresAt });
        });

        // Scheduled-job run history + Job Manager schedule overrides (mt6_3) — the checkout-expiry sweep.
        modelBuilder.ConfigureJobRuns();
        modelBuilder.ConfigureScheduleOverrides();

        modelBuilder.AddInboxStateEntity();
        modelBuilder.AddOutboxMessageEntity();
        modelBuilder.AddOutboxStateEntity();
    }
}
