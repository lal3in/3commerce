using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit D2 (ADR-0092): the <c>WebhookSecretAccountBinding</c> migration binds the secrets account activation registered
/// (<c>auto: {account name} activated</c>) to that account — only when exactly one account of that name and provider still
/// has its endpoint registered — and leaves every other secret a platform secret, active as before. Existing payments keep
/// no account. A scratch database is migrated to the migration BEFORE it, rows are written the old way, then it runs.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class WebhookSecretAccountBindingMigrationTests(Phase4Fixture fixture)
{
    private const string Before = "20261215235502_PaymentTenantBinding";

    [Fact]
    public async Task Auto_registered_secrets_are_bound_to_their_account_and_the_rest_stay_platform_secrets()
    {
        var connection = await fixture.CreateScratchDatabaseAsync($"payments_whsec_{Guid.NewGuid():N}");
        await using var db = new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseNpgsql(connection, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Before);

        Guid tenant = Guid.CreateVersion7(), shop = Guid.CreateVersion7(), suspended = Guid.CreateVersion7();
        Guid twinA = Guid.CreateVersion7(), twinB = Guid.CreateVersion7(), paypal = Guid.CreateVersion7();
        Guid autoShop = Guid.CreateVersion7(), autoSuspended = Guid.CreateVersion7(), autoTwin = Guid.CreateVersion7();
        Guid autoWrongProvider = Guid.CreateVersion7(), manual = Guid.CreateVersion7(), payment = Guid.CreateVersion7();

        // Test-generated ids only (no input). "Twin" names two registered accounts: ambiguous, so not bound.
        var seed = $"""
            INSERT INTO payments."PaymentAccounts" ("Id","TenantId","StorefrontId","Name","Provider","Mode","State","IsDefaultForStorefront","CreatedAt","UpdatedAt","WebhookEndpointId","WebhookUrl")
            VALUES
              ('{shop}','{tenant}','{Guid.CreateVersion7()}','Shop','Stripe',1,2,true,now(),now(),'we_shop','http://gw/webhooks/stripe'),
              ('{suspended}','{tenant}','{Guid.CreateVersion7()}','Old','stripe',1,3,false,now(),now(),NULL,NULL),
              ('{twinA}','{tenant}','{Guid.CreateVersion7()}','Twin','stripe',1,2,false,now(),now(),'we_t1','http://gw/webhooks/stripe'),
              ('{twinB}','{Guid.CreateVersion7()}','{Guid.CreateVersion7()}','Twin','stripe',1,2,false,now(),now(),'we_t2','http://gw/webhooks/stripe'),
              ('{paypal}','{tenant}','{Guid.CreateVersion7()}','Wallet','paypal',1,2,false,now(),now(),'we_pp','http://gw/webhooks/paypal');
            INSERT INTO payments."WebhookSecrets" ("Id","Provider","Secret","Label","Active","CreatedAt")
            VALUES
              ('{autoShop}','stripe','whsec_shop','auto: Shop activated',true,now()),
              ('{autoSuspended}','stripe','whsec_old','auto: Old activated',true,now()),
              ('{autoTwin}','stripe','whsec_twin','auto: Twin activated',true,now()),
              ('{autoWrongProvider}','stripe','whsec_wallet','auto: Wallet activated',true,now()),
              ('{manual}','stripe','whsec_manual','live key 2026-07',true,now());
            INSERT INTO payments."Payments" ("Id","TenantId","OrderId","Kind","PaymentIntentId","AmountMinor","TaxMinor","ShippingMinor","Currency","Status","RefundedMinor","SavePaymentMethodRequested","CreatedAt")
            VALUES ('{payment}','{tenant}','{Guid.CreateVersion7()}',1,'pi_legacy',1000,0,0,'EUR',2,0,false,now());
            """;
        await db.Database.ExecuteSqlRawAsync(seed);

        await migrator.MigrateAsync();

        var secrets = await db.WebhookSecrets.AsNoTracking().ToDictionaryAsync(s => s.Id);
        Assert.Equal(shop, secrets[autoShop].PaymentAccountId);       // provider compared case-insensitively
        Assert.Null(secrets[autoSuspended].PaymentAccountId);         // its endpoint was disabled: stays a platform secret
        Assert.Null(secrets[autoTwin].PaymentAccountId);              // ambiguous name
        Assert.Null(secrets[autoWrongProvider].PaymentAccountId);     // the named account is another provider's
        Assert.Null(secrets[manual].PaymentAccountId);                // pasted by an operator: the platform's
        Assert.All(secrets.Values, s => Assert.True(s.Active));       // nothing is retired by the migration

        Assert.Null((await db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment)).PaymentAccountId);
    }
}
