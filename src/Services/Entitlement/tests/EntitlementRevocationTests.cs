using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Entitlement.Domain;
using ThreeCommerce.Entitlement.Infrastructure;
using EntitlementRecord = ThreeCommerce.Entitlement.Domain.Entitlement;

namespace ThreeCommerce.Entitlement.Tests;

/// <summary>
/// A fully refunded or charged-back recurring purchase loses its access (audit E3 / money F21, decision D2, ADR-0096): the
/// real <see cref="EntitlementRevocationConsumer"/> on the test harness cancels every entitlement of the order, or only the
/// named product lines (a renewal's own charge), never another tenant's or another order's — and a redelivery changes
/// nothing more.
/// </summary>
public class EntitlementRevocationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid Tenant = Guid.Parse("0196f000-0000-7000-8000-00000000e3e3");

    [Fact]
    public async Task A_whole_order_revocation_cancels_every_entitlement_of_the_order_only()
    {
        var name = Guid.NewGuid().ToString();
        var order = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await SeedAsync(name, Issue(order, FulfilmentType.Subscription), Issue(order, FulfilmentType.DigitalDownload),
            Issue(other, FulfilmentType.Subscription), Issue(order, FulfilmentType.Subscription, tenant: Guid.CreateVersion7()));

        await PublishAsync(name, new EntitlementsRevoked(Tenant, order, null, "refunded", Now));

        await using var db = Db(name);
        var all = await db.Entitlements.AsNoTracking().ToListAsync();
        Assert.All(all.Where(e => e.OrderId == order && e.TenantId == Tenant), e => Assert.Equal(EntitlementStatus.Cancelled, e.Status));
        Assert.Equal(2, all.Count(e => e.Status == EntitlementStatus.Active)); // the other order's and the other tenant's
    }

    [Fact]
    public async Task A_line_revocation_cancels_only_that_product_line_and_a_redelivery_changes_nothing()
    {
        var name = Guid.NewGuid().ToString();
        var order = Guid.CreateVersion7();
        var plan = Issue(order, FulfilmentType.Subscription);
        var download = Issue(order, FulfilmentType.DigitalDownload);
        await SeedAsync(name, plan, download);

        var revoked = new EntitlementsRevoked(Tenant, order, [new RevokedEntitlementLine(plan.ProductId, plan.VariantId)], "charged_back", Now);
        await PublishAsync(name, revoked);
        await PublishAsync(name, revoked);

        await using var db = Db(name);
        Assert.Equal(EntitlementStatus.Cancelled, (await db.Entitlements.AsNoTracking().SingleAsync(e => e.Id == plan.Id)).Status);
        Assert.Equal(EntitlementStatus.Active, (await db.Entitlements.AsNoTracking().SingleAsync(e => e.Id == download.Id)).Status);
    }

    private static EntitlementRecord Issue(Guid order, FulfilmentType type, Guid? tenant = null) =>
        EntitlementRecord.Issue(tenant ?? Tenant, order, "buyer@example.com", Guid.CreateVersion7(), Guid.CreateVersion7(), type, Now)!;

    private static EntitlementDbContext Db(string name) =>
        new(new DbContextOptionsBuilder<EntitlementDbContext>().UseInMemoryDatabase(name).Options);

    private static async Task SeedAsync(string name, params EntitlementRecord[] entitlements)
    {
        await using var db = Db(name);
        db.Entitlements.AddRange(entitlements);
        await db.SaveChangesAsync();
    }

    private static async Task PublishAsync(string name, EntitlementsRevoked message)
    {
        await using var services = new ServiceCollection()
            .AddDbContext<EntitlementDbContext>(o => o.UseInMemoryDatabase(name))
            .AddLogging()
            .AddMassTransitTestHarness(x => x.AddConsumer<EntitlementRevocationConsumer>())
            .BuildServiceProvider(true);
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(message);
            Assert.True(await harness.Consumed.Any<EntitlementsRevoked>());
            var consumed = Assert.Single((await harness.Consumed.SelectAsync<EntitlementsRevoked>().ToListAsync()));
            Assert.Null(consumed.Exception);
        }
        finally
        {
            await harness.Stop();
        }
    }
}
