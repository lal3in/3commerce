using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Domain.Xero;

namespace ThreeCommerce.Payments.Infrastructure;

public class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    /// <summary>The partial unique index over dispute reversal / reinstatement references (ADR-0094).</summary>
    public const string DisputeReferenceIndex = "IX_JournalEntries_DisputeReference";

    /// <summary>The references <see cref="DisputeReferenceIndex"/> covers: <c>…:chargeback</c> and <c>…:chargeback-reinstate</c>.</summary>
    public const string DisputeReferenceFilter =
        "\"Reference\" LIKE '%:chargeback' OR \"Reference\" LIKE '%:chargeback-reinstate'";

    public DbSet<LedgerAccount> LedgerAccounts => Set<LedgerAccount>();
    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();
    public DbSet<JournalLine> JournalLines => Set<JournalLine>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<VoidPayment> VoidPayments => Set<VoidPayment>();
    public DbSet<Refund> Refunds => Set<Refund>();
    public DbSet<WebhookInboxEntry> WebhookInbox => Set<WebhookInboxEntry>();
    public DbSet<UnmatchedWebhookEvent> UnmatchedWebhookEvents => Set<UnmatchedWebhookEvent>();
    public DbSet<OrderCancellation> OrderCancellations => Set<OrderCancellation>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<SyncRun> SyncRuns => Set<SyncRun>();
    public DbSet<PaymentAccount> PaymentAccounts => Set<PaymentAccount>();
    public DbSet<SupplierBankAccount> SupplierBankAccounts => Set<SupplierBankAccount>();
    public DbSet<PayoutInstruction> PayoutInstructions => Set<PayoutInstruction>();
    public DbSet<SupplierPayablePolicy> SupplierPayablePolicies => Set<SupplierPayablePolicy>();
    public DbSet<SupplierPayable> SupplierPayables => Set<SupplierPayable>();
    public DbSet<XeroAccountMapping> XeroAccountMappings => Set<XeroAccountMapping>();
    public DbSet<PaymentCustomer> PaymentCustomers => Set<PaymentCustomer>();
    public DbSet<SavedPaymentMethod> SavedPaymentMethods => Set<SavedPaymentMethod>();
    public DbSet<Mandate> Mandates => Set<Mandate>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<SubscriptionRenewal> SubscriptionRenewals => Set<SubscriptionRenewal>();
    public DbSet<SubscriptionChargeAttempt> SubscriptionChargeAttempts => Set<SubscriptionChargeAttempt>();
    public DbSet<StorefrontBillingSchedule> StorefrontBillingSchedules => Set<StorefrontBillingSchedule>();
    public DbSet<UsageCharge> UsageCharges => Set<UsageCharge>();
    public DbSet<UsageChargeAttempt> UsageChargeAttempts => Set<UsageChargeAttempt>();
    public DbSet<JobRun> JobRuns => Set<JobRun>();
    public DbSet<WebhookSecret> WebhookSecrets => Set<WebhookSecret>();
    public DbSet<StorefrontLedgerAccounts> StorefrontLedgerAccounts => Set<StorefrontLedgerAccounts>();

    /// <summary>Payments' copy of the seller's EU distance-sales running total (ADR-0063 § 16, OSS threshold crossing).</summary>
    public DbSet<EuDistanceSaleCopy> EuDistanceSaleCopies => Set<EuDistanceSaleCopy>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ConfigureJobRuns();
        modelBuilder.ConfigureScheduleOverrides();

        modelBuilder.Entity<Subscription>(subscription =>
        {
            subscription.Property(x => x.BillingPeriod).HasConversion<string>().HasMaxLength(12);
            subscription.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
            subscription.Property(x => x.Currency).HasMaxLength(3);
            // Units covered (ADR-0057 amendment 2026-10-27); existing rows were priced for one unit, so they default to 1.
            subscription.Property(x => x.Quantity).HasDefaultValue(1);
            subscription.Property(x => x.CustomerEmail).HasMaxLength(256);
            subscription.Property(x => x.TaxScheme).HasConversion<string>().HasMaxLength(16); // ADR-0063 § 16: OSS renewals
            subscription.Property(x => x.TaxDestinationCountry).HasMaxLength(2);
            subscription.Property(x => x.ProviderCustomerId).HasMaxLength(255);
            subscription.Property(x => x.ProviderPaymentMethodId).HasMaxLength(255);
            subscription.HasIndex(x => new { x.OrderId, x.ProductId, x.VariantId }).IsUnique();
            subscription.HasIndex(x => new { x.TenantId, x.CustomerEmail });
            // The per-storefront auto-renew sweep filters on (StorefrontId, Status, CurrentPeriodEnd).
            subscription.HasIndex(x => new { x.StorefrontId, x.Status, x.CurrentPeriodEnd });
            // Renewal history hangs off the aggregate's backing field, saved in the same unit of work.
            subscription.HasMany(x => x.Renewals).WithOne().HasForeignKey(r => r.SubscriptionId);
            subscription.Metadata.FindNavigation(nameof(Subscription.Renewals))!
                .SetPropertyAccessMode(PropertyAccessMode.Field);
        });

        // Dunning (ADR-0057 amendment 2026-10-27): the reason is a short outcome name.
        modelBuilder.Entity<Subscription>().Property(x => x.LastFailureReason).HasMaxLength(24);
        // The nightly dunning sweep filters PastDue subscriptions per storefront, like the auto-renew sweep.
        modelBuilder.Entity<Subscription>().HasIndex(x => new { x.StorefrontId, x.Status, x.DunningStartedAt });

        modelBuilder.Entity<SubscriptionChargeAttempt>(attempt =>
        {
            attempt.Property(x => x.IdempotencyKey).HasMaxLength(160);
            attempt.Property(x => x.Currency).HasMaxLength(3);
            attempt.Property(x => x.Outcome).HasMaxLength(24);
            attempt.Property(x => x.PaymentIntentId).HasMaxLength(255);
            attempt.Property(x => x.Trigger).HasConversion<string>().HasMaxLength(16);
            attempt.HasIndex(x => x.IdempotencyKey).IsUnique();
            attempt.HasIndex(x => x.PaymentIntentId); // the provider's success event finds its attempt by intent id
            attempt.HasIndex(x => new { x.SubscriptionId, x.PeriodEnd });
        });

        // Usage charges and their attempts (usage_charge_failure_feedback, owner decision 2026-10-27): dunned like renewals.
        modelBuilder.Entity<UsageCharge>(charge =>
        {
            charge.Property(x => x.Kind).HasConversion<string>().HasMaxLength(12);
            charge.Property(x => x.Meter).HasConversion<string>().HasMaxLength(16);
            charge.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
            charge.Property(x => x.CustomerEmail).HasMaxLength(256);
            charge.Property(x => x.Currency).HasMaxLength(3);
            charge.Property(x => x.Reference).HasMaxLength(160);
            charge.Property(x => x.Description).HasMaxLength(256);
            charge.Property(x => x.LastFailureReason).HasMaxLength(24);
            charge.Property(x => x.ProviderCustomerId).HasMaxLength(200);
            charge.Property(x => x.ProviderPaymentMethodId).HasMaxLength(200);
            charge.HasIndex(x => x.Reference).IsUnique(); // one charge per Usage reference, whatever the redelivery
            charge.HasIndex(x => new { x.Status, x.DunningStartedAt }); // the retry sweep
        });

        modelBuilder.Entity<UsageChargeAttempt>(attempt =>
        {
            attempt.Property(x => x.IdempotencyKey).HasMaxLength(170);
            attempt.Property(x => x.Currency).HasMaxLength(3);
            attempt.Property(x => x.Outcome).HasMaxLength(24);
            attempt.Property(x => x.PaymentIntentId).HasMaxLength(255);
            attempt.Property(x => x.Trigger).HasConversion<string>().HasMaxLength(16);
            attempt.HasIndex(x => x.IdempotencyKey).IsUnique();
            attempt.HasIndex(x => x.PaymentIntentId); // a late provider success event finds its attempt by intent id
            attempt.HasIndex(x => new { x.UsageChargeId, x.Attempt });
        });

        modelBuilder.Entity<SubscriptionRenewal>(renewal =>
        {
            renewal.Property(x => x.Currency).HasMaxLength(3);
            renewal.HasIndex(x => x.SubscriptionId);
            renewal.HasIndex(x => new { x.SubscriptionId, x.Sequence }).IsUnique();
        });

        modelBuilder.Entity<StorefrontBillingSchedule>(schedule =>
        {
            schedule.HasKey(x => x.StorefrontId);
        });

        modelBuilder.HasDefaultSchema("payments");

        modelBuilder.Entity<LedgerAccount>().HasKey(a => a.Code);

        modelBuilder.Entity<JournalEntry>(e =>
        {
            e.HasIndex(x => x.Reference);
            // A payment's dispute reversal and its reinstatement are booked at most ONCE each, whatever races (ADR-0094):
            // Stripe sends charge.dispute.created and charge.dispute.funds_withdrawn together under distinct event ids, and
            // both book the same {payment}:chargeback reference. Partial, because other references (sales, refunds, RMA
            // COGS) are not audited for legitimate reuse; the second writer gets 23505 and the webhook answers 409.
            e.HasIndex(x => x.Reference, DisputeReferenceIndex)
                .IsUnique()
                .HasFilter(DisputeReferenceFilter);
            e.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.EntryId);
        });

        modelBuilder.Entity<JournalLine>(l =>
        {
            l.HasIndex(x => x.AccountCode);
            l.Property(x => x.Currency).HasMaxLength(3);
            l.HasIndex(x => new { x.AccountCode, x.Currency }); // per-(account,currency) balance rollups
            l.ToTable(t =>
            {
                t.HasCheckConstraint("ck_line_nonneg", "\"DebitMinor\" >= 0 AND \"CreditMinor\" >= 0");
                t.HasCheckConstraint("ck_line_one_side", "(\"DebitMinor\" = 0) <> (\"CreditMinor\" = 0)");
            });
        });

        modelBuilder.Entity<StorefrontLedgerAccounts>(s =>
        {
            s.HasKey(x => x.StorefrontId);
            s.Property(x => x.ReceivableAccountCode).HasMaxLength(80);
            s.Property(x => x.RevenueAccountCode).HasMaxLength(80);
            s.Property(x => x.TaxAccountCode).HasMaxLength(80);
            s.Property(x => x.TaxJurisdiction).HasMaxLength(6).HasDefaultValue(string.Empty);
            s.HasIndex(x => x.TenantId); // the admin ledger's storefront → tenant attribution (ADR-0091)
        });

        // ADR-0063 § 16, OSS threshold crossing: Ordering's running-total rows, keyed like the source so a redelivery counts
        // once; a renewal sums them per (tenant, year, currency), which the index serves without touching the other columns.
        modelBuilder.Entity<EuDistanceSaleCopy>(sale =>
        {
            sale.HasKey(x => new { x.OrderId, x.DestinationCountry, x.SourceReference });
            sale.Property(x => x.DestinationCountry).HasMaxLength(2);
            sale.Property(x => x.SourceReference).HasMaxLength(200);
            sale.Property(x => x.HomeCountry).HasMaxLength(2);
            sale.Property(x => x.Currency).HasMaxLength(3);
            sale.HasIndex(x => new { x.TenantId, x.Year, x.Currency }).IncludeProperties(x => x.NetMinor);
        });

        modelBuilder.Entity<Payment>(p =>
        {
            // One CHECKOUT payment per order; a renewal shares its subscription's order, a usage charge has none
            // (renewal_usage_refund_path). Each renewal / usage charge is unique by the journal reference that booked it.
            p.Property(x => x.Kind).HasDefaultValue(PaymentKind.Order);
            p.HasIndex(x => x.OrderId).IsUnique().HasFilter("\"Kind\" = 1");
            p.HasIndex(x => x.ChargeReference).IsUnique().HasFilter("\"ChargeReference\" IS NOT NULL");
            // ADR-0063 § 16: the OSS part of the tax by destination (FR:200,IT:150); null = none.
            p.Property(x => x.OssTax).HasMaxLength(400);
            p.Ignore(x => x.OssTaxShares);
            p.Property(x => x.ChargeReference).HasMaxLength(200);
            p.HasIndex(x => x.SubscriptionId);
            p.HasIndex(x => x.PaymentIntentId);
            // Admin reads and refunds are bound to the payment's tenant (audit D1, ADR-0091).
            p.HasIndex(x => new { x.TenantId, x.StorefrontId });
            p.Property(x => x.Currency).HasMaxLength(3);

            // Numeric enum on the wire and at rest (platform invariant); legacy rows backfill to
            // Card / stripe, which is exactly what they were before the column existed.
            p.Property(x => x.MethodKind).HasDefaultValue(PaymentMethodKind.Card);
            p.Property(x => x.Provider).HasMaxLength(40).HasDefaultValue(LedgerProviders.Default);

            // Legacy rows predate the dispute sub-status column; None is exactly their prior meaning.
            p.Property(x => x.DisputeStatus).HasDefaultValue(DisputeStatus.None);
            p.Property(x => x.ProviderDisputeId).HasMaxLength(255);

            // Every status change is checked against the status it was read with (ADR-0076): the success webhook and the
            // OrderCancelled consumer can move the same Pending payment at once (Succeeded vs Voided), and the later of the
            // two now fails (webhook → 5xx → redelivered; consumer → retried) and re-decides from the winner's status,
            // instead of silently overwriting it — a sale booked on a payment then marked Voided would never be refunded.
            p.Property(x => x.Status).IsConcurrencyToken();
            // …and against the refunded amount it was read with (ADR-0094): a dispute reverses what is still un-refunded,
            // so a chargeback computed before a partial refund committed would reverse that refund a second time. The
            // refund itself locks the row before its provider call (PaymentRowLock), so it never acts on a stale amount.
            p.Property(x => x.RefundedMinor).IsConcurrencyToken();
        });

        modelBuilder.Entity<VoidPayment>(v =>
        {
            // One void record per original payment — the processor upserts idempotently on this.
            v.HasIndex(x => x.OriginalPaymentId).IsUnique();
            v.HasIndex(x => x.OrderId);
            v.Property(x => x.Currency).HasMaxLength(3);
            v.Property(x => x.PaymentIntentId).HasMaxLength(255);
            v.Property(x => x.ProviderDisputeId).HasMaxLength(255);
            v.Property(x => x.Reason).HasMaxLength(120);
        });

        modelBuilder.Entity<Mandate>(m =>
        {
            m.HasIndex(x => x.UserId);
            m.HasIndex(x => x.ProviderSetupIntentId);
            m.Property(x => x.Provider).HasMaxLength(40);
            m.Property(x => x.Currency).HasMaxLength(3);
            m.Property(x => x.ProviderSetupIntentId).HasMaxLength(255);
            m.Property(x => x.ProviderMandateId).HasMaxLength(255);
            m.Property(x => x.ProviderPaymentMethodId).HasMaxLength(255);
        });

        modelBuilder.Entity<Refund>(r =>
        {
            r.HasIndex(x => x.OrderId);
            r.HasIndex(x => x.TenantId); // the refunded payment's tenant (ADR-0091)
        });

        modelBuilder.Entity<PaymentAccount>(account =>
        {
            account.Property(x => x.Name).HasMaxLength(120);
            account.Property(x => x.Provider).HasMaxLength(40);
            account.Property(x => x.ExternalAccountRef).HasMaxLength(200);
            account.Property(x => x.WebhookEndpointId).HasMaxLength(255);
            account.Property(x => x.WebhookUrl).HasMaxLength(500);
            account.HasIndex(x => new { x.TenantId, x.StorefrontId, x.IsDefaultForStorefront });
        });

        modelBuilder.Entity<SupplierBankAccount>(account =>
        {
            account.Property(x => x.AccountName).HasMaxLength(160);
            account.Property(x => x.BankCountry).HasMaxLength(2);
            account.Property(x => x.RoutingNumberMasked).HasMaxLength(40);
            account.Property(x => x.AccountNumberMasked).HasMaxLength(40);
            account.Property(x => x.AccountTokenRef).HasMaxLength(200);
            account.Property(x => x.ApprovalReason).HasMaxLength(500);
            account.HasIndex(x => new { x.TenantId, x.SupplierEntityId, x.State });
        });

        modelBuilder.Entity<PayoutInstruction>(instruction =>
        {
            instruction.HasIndex(x => new { x.TenantId, x.SupplierEntityId, x.Active });
        });

        modelBuilder.Entity<SupplierPayablePolicy>(policy =>
        {
            policy.HasIndex(x => new { x.TenantId, x.SupplierEntityId, x.Active });
        });

        modelBuilder.Entity<SupplierPayable>(payable =>
        {
            payable.Property(x => x.Currency).HasMaxLength(3);
            payable.HasIndex(x => new { x.TenantId, x.SupplierEntityId, x.OrderId });
        });

        modelBuilder.Entity<PaymentCustomer>(customer =>
        {
            customer.Property(x => x.Provider).HasMaxLength(40);
            customer.Property(x => x.ProviderCustomerId).HasMaxLength(200);
            customer.Property(x => x.Email).HasMaxLength(256);
            customer.HasIndex(x => new { x.TenantId, x.UserId, x.Provider }).IsUnique();
            customer.HasIndex(x => new { x.TenantId, x.Email }); // a usage charge finds the customer's default card by email
            customer.HasMany(x => x.PaymentMethods).WithOne().HasForeignKey(x => x.PaymentCustomerId);
        });

        modelBuilder.Entity<SavedPaymentMethod>(method =>
        {
            method.Property(x => x.Provider).HasMaxLength(40);
            method.Property(x => x.ProviderPaymentMethodId).HasMaxLength(200);
            method.Property(x => x.Brand).HasMaxLength(40);
            method.Property(x => x.Last4).HasMaxLength(4);
            // mem_2: the card's own billing address — the address book's bounds (CardBillingAddress).
            method.Ignore(x => x.BillingAddress);
            method.Property(x => x.BillingName).HasMaxLength(CardBillingAddress.NameMaxLength);
            method.Property(x => x.BillingLine1).HasMaxLength(CardBillingAddress.Line1MaxLength);
            method.Property(x => x.BillingCity).HasMaxLength(CardBillingAddress.CityMaxLength);
            method.Property(x => x.BillingRegion).HasMaxLength(CardBillingAddress.RegionMaxLength);
            method.Property(x => x.BillingPostcode).HasMaxLength(CardBillingAddress.PostcodeMaxLength);
            method.Property(x => x.BillingCountry).HasMaxLength(2);
            method.HasIndex(x => new { x.TenantId, x.UserId, x.State });
            method.HasIndex(x => new { x.PaymentCustomerId, x.ProviderPaymentMethodId }).IsUnique();
        });

        modelBuilder.Entity<WebhookInboxEntry>().HasKey(x => x.EventId);

        // Webhook events whose intent is not known yet (ADR-0075): redelivered by the provider until matched or the
        // retry window runs out. LastSeenAt drives the purge of events the provider stopped redelivering.
        // Orders Payments knows were cancelled (ADR-0076), keyed by order id like the payments they guard — platform-scoped,
        // no RLS (OrderCancelled carries no tenant; the order id is the secret-free key, like WebhookInbox's event id).
        modelBuilder.Entity<OrderCancellation>(c =>
        {
            c.HasKey(x => x.OrderId);
            c.Property(x => x.Reason).HasMaxLength(500);
        });

        modelBuilder.Entity<UnmatchedWebhookEvent>(u =>
        {
            u.HasKey(x => x.EventId);
            u.Property(x => x.EventId).HasMaxLength(255);
            u.Property(x => x.PaymentIntentId).HasMaxLength(255);
            u.HasIndex(x => x.LastSeenAt);
        });

        // Signing-secret registry (def_2): platform-scoped (webhooks carry no tenant); resolution
        // filters Provider+Active, newest first.
        modelBuilder.Entity<WebhookSecret>(ws =>
        {
            ws.Property(s => s.Provider).HasMaxLength(32);
            ws.Property(s => s.Label).HasMaxLength(128);
            ws.HasIndex(s => new { s.Provider, s.Active });
            // A secret signs for one payment account's endpoint, or for the platform's (null) — audit D2, ADR-0092.
            ws.HasIndex(s => new { s.PaymentAccountId, s.Active });
            ws.HasOne<PaymentAccount>().WithMany().HasForeignKey(s => s.PaymentAccountId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<IdempotencyRecord>().HasKey(x => x.Key);
        modelBuilder.Entity<SyncRun>(s =>
        {
            s.HasKey(x => x.Id);
            s.HasIndex(x => x.Reference).IsUnique();
        });

        modelBuilder.Entity<XeroAccountMapping>(mapping =>
        {
            mapping.Property(x => x.LedgerAccountCode).HasMaxLength(80);
            mapping.Property(x => x.XeroAccountCode).HasMaxLength(40);
            mapping.HasIndex(x => new { x.TenantId, x.Scope, x.LedgerAccountCode });
        });

        // MassTransit transactional outbox + inbox tables (ADR-0007).
        modelBuilder.AddInboxStateEntity();
        modelBuilder.AddOutboxMessageEntity();
        modelBuilder.AddOutboxStateEntity();
    }
}
