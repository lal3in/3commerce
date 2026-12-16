using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Migrations;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit D1 (ADR-0091): the <c>PaymentTenantBinding</c> migration attributes every payment, refund and storefront ledger
/// projection written before the tenant columns. A scratch database is migrated to the migration BEFORE it, rows are written
/// the way the old schema held them, and the real migration then runs: each payment gets the tenant the data proves (its
/// subscription's, its usage charge's, its subscription order's, its storefront's payment account's), the rest the seeded
/// default; each refund its payment's; each storefront projection its payment account's (else stays NULL).
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class PaymentTenantBackfillTests(Phase4Fixture fixture)
{
    private const string Before = "20261203202016_CancelledOrderPayments";
    private static readonly Guid Default = Guid.Parse(PaymentTenantBinding.SeededDefaultTenant);

    [Fact]
    public async Task Existing_payments_refunds_and_storefront_projections_get_the_tenant_their_data_proves()
    {
        var connection = await fixture.CreateScratchDatabaseAsync($"payments_backfill_{Guid.NewGuid():N}");
        await using var db = new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseNpgsql(connection, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Before);

        Guid tenantSub = Guid.CreateVersion7(), tenantUsage = Guid.CreateVersion7(), tenantStore = Guid.CreateVersion7();
        Guid subId = Guid.CreateVersion7(), subOrder = Guid.CreateVersion7(), store = Guid.CreateVersion7(), otherStore = Guid.CreateVersion7();
        Guid renewalPay = Guid.CreateVersion7(), usagePay = Guid.CreateVersion7(), subOrderPay = Guid.CreateVersion7();
        Guid storePay = Guid.CreateVersion7(), orphanPay = Guid.CreateVersion7();
        Guid storeOrder = Guid.CreateVersion7(), orphanOrder = Guid.CreateVersion7();
        Guid refundByIntent = Guid.CreateVersion7(), refundByOrder = Guid.CreateVersion7(), refundOrphan = Guid.CreateVersion7();
        const string usageRef = "overage-backfill-1";

        // The pre-migration shape: no TenantId on payments / refunds / projections. Test-generated ids only (no input).
        var seed = $"""
            INSERT INTO payments."Subscriptions" ("Id","TenantId","OrderId","CustomerEmail","ProductId","BillingPeriod","PriceMinor","Currency","Status","CurrentPeriodStart","CurrentPeriodEnd","CreatedAt","UpdatedAt")
            VALUES ('{subId}','{tenantSub}','{subOrder}','b@x.test','{Guid.CreateVersion7()}',2,1000,'EUR',2,now(),now() + interval '1 month',now(),now());
            INSERT INTO payments."UsageCharges" ("Id","TenantId","CustomerEmail","Kind","Meter","Quantity","UnitPriceMinor","PriceMinor","Currency","Reference","Description","Status","AttemptCount","CreatedAt","UpdatedAt")
            VALUES ('{Guid.CreateVersion7()}','{tenantUsage}','u@x.test','Overage','Token',1,100,100,'EUR','{usageRef}','usage','Settled',1,now(),now());
            INSERT INTO payments."PaymentAccounts" ("Id","TenantId","StorefrontId","Name","Provider","Mode","State","IsDefaultForStorefront","CreatedAt","UpdatedAt")
            VALUES ('{Guid.CreateVersion7()}','{tenantStore}','{store}','acct','stripe',1,1,true,now(),now());
            INSERT INTO payments."StorefrontLedgerAccounts" ("StorefrontId","ReceivableAccountCode","RevenueAccountCode","TaxAccountCode","TaxInclusive","UpdatedAt")
            VALUES ('{store}','r','v','t',false,now()), ('{otherStore}','r2','v2','t2',false,now());
            INSERT INTO payments."Payments" ("Id","OrderId","Kind","ChargeReference","SubscriptionId","StorefrontId","PaymentIntentId","AmountMinor","TaxMinor","ShippingMinor","Currency","Status","RefundedMinor","SavePaymentMethodRequested","CreatedAt")
            VALUES
              ('{renewalPay}','{subOrder}',2,'renew-{subId}-2','{subId}',NULL,'pi_renew',1000,0,0,'EUR',2,0,false,now()),
              ('{usagePay}','00000000-0000-0000-0000-000000000000',3,'{usageRef}',NULL,NULL,'pi_usage',100,0,0,'EUR',2,0,false,now()),
              ('{subOrderPay}','{subOrder}',1,NULL,NULL,NULL,'pi_suborder',1000,0,0,'EUR',2,0,false,now()),
              ('{storePay}','{storeOrder}',1,NULL,NULL,'{store}','pi_store',5000,0,0,'EUR',2,0,false,now()),
              ('{orphanPay}','{orphanOrder}',1,NULL,NULL,NULL,'pi_orphan',700,0,0,'EUR',2,0,false,now());
            INSERT INTO payments."Refunds" ("Id","OrderId","PaymentIntentId","AmountMinor","Status","CreatedAt")
            VALUES
              ('{refundByIntent}','{subOrder}','pi_renew',100,2,now()),
              ('{refundByOrder}','{storeOrder}','pi_gone',100,2,now()),
              ('{refundOrphan}','{Guid.CreateVersion7()}','pi_nowhere',100,2,now());
            """;
        await db.Database.ExecuteSqlRawAsync(seed);

        await migrator.MigrateAsync();

        var payments = await db.Payments.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.TenantId);
        Assert.Equal(tenantSub, payments[renewalPay]);
        Assert.Equal(tenantUsage, payments[usagePay]);
        Assert.Equal(tenantSub, payments[subOrderPay]);
        Assert.Equal(tenantStore, payments[storePay]);
        Assert.Equal(Default, payments[orphanPay]);

        var refunds = await db.Refunds.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.TenantId);
        Assert.Equal(tenantSub, refunds[refundByIntent]);
        Assert.Equal(tenantStore, refunds[refundByOrder]);
        Assert.Equal(Default, refunds[refundOrphan]);

        var projections = await db.StorefrontLedgerAccounts.AsNoTracking().ToDictionaryAsync(s => s.StorefrontId, s => s.TenantId);
        Assert.Equal(tenantStore, projections[store]);
        Assert.Null(projections[otherStore]);

        // No zero tenant is left behind, and the zero default is gone (every writer must now set the tenant).
        Assert.False(await db.Payments.AnyAsync(p => p.TenantId == Guid.Empty));
        Assert.False(await db.Refunds.AnyAsync(r => r.TenantId == Guid.Empty));
        var defaults = await db.Database.SqlQueryRaw<string>("""
            SELECT coalesce(column_default, '') AS "Value" FROM information_schema.columns
            WHERE table_schema = 'payments' AND column_name = 'TenantId' AND table_name IN ('Payments', 'Refunds')
            """).ToListAsync();
        Assert.All(defaults, d => Assert.Equal(string.Empty, d));
    }
}
