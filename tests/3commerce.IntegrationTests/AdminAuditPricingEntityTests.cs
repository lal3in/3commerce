using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Tenancy;
using ThreeCommerce.Entity.Infrastructure;
using ThreeCommerce.Identity.Domain;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit E5 (ADR-0098) for the services the Operations fixture does not host: a price created through the Pricing admin API and
/// the Entity supplier-onboarding start / customer link / unlink each record exactly ONE audit entry under the acting tenant,
/// in the same SaveChanges as the change (Entity: also in its local hash chain), and the matching AuditEntryRecorded reaches
/// the broker. A refused change (a negative price, a duplicate link) records nothing.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase2Collection.Name)]
public class AdminAuditPricingEntityTests(Phase2Fixture fixture)
{
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _actor = Guid.CreateVersion7();

    private async Task<(IBusControl Bus, ConcurrentQueue<AuditEntryRecorded> Audited)> ProbeAsync()
    {
        var audited = new ConcurrentQueue<AuditEntryRecorded>();
        var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            cfg.Host(new Uri(fixture.RabbitMqUri));
            cfg.ReceiveEndpoint($"admin-audit-probe-{Guid.NewGuid():N}", e =>
            {
                e.AutoDelete = true;
                e.Durable = false;
                e.Handler<AuditEntryRecorded>(ctx =>
                {
                    if (ctx.Message.TenantId == _tenantId)
                    {
                        audited.Enqueue(ctx.Message);
                    }

                    return Task.CompletedTask;
                });
            });
        });
        await bus.StartAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);
        return (bus, audited);
    }

    private static async Task<AuditEntryRecorded> WaitForAsync(ConcurrentQueue<AuditEntryRecorded> queue, string action, string resourceId)
    {
        AuditEntryRecorded? found = null;
        await Eventually.UntilAsync(
            () => Task.FromResult((found = queue.FirstOrDefault(a => a.Action == action && a.ResourceId == resourceId)) is not null),
            () => new TimeoutException($"No AuditEntryRecorded '{action}' for {resourceId}."),
            TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(250));
        return found!;
    }

    [Fact]
    public async Task A_price_created_through_the_admin_api_is_audited_once_under_the_acting_tenant()
    {
        var (probe, audited) = await ProbeAsync();
        try
        {
            using var pricing = fixture.CreatePricingFactory();
            using var admin = pricing.CreateClient();
            admin.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName,
                fixture.MintInternalClaims(_actor, Roles.Admin, tenantId: _tenantId.ToString()));

            var created = await admin.PostAsJsonAsync("/admin/prices",
                new { productId = Guid.CreateVersion7(), amountMinor = 1999, currency = "USD" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var priceId = (await created.Content.ReadFromJsonAsync<IdDto>())!.Id;

            var entry = await WaitForAsync(audited, "pricing.price.create", priceId.ToString());
            Assert.Equal(_tenantId, entry.TenantId);
            Assert.Equal(_actor, entry.ActorId);
            Assert.Contains("1999 USD", entry.Summary);
            Assert.Single(audited, a => a.Action == "pricing.price.create");

            // A refused price (negative amount) is a 400 and records nothing.
            var refused = await admin.PostAsJsonAsync("/admin/prices",
                new { productId = Guid.CreateVersion7(), amountMinor = -5, currency = "USD" });
            Assert.False(refused.IsSuccessStatusCode);
            await Task.Delay(1500);
            Assert.Single(audited, a => a.Action == "pricing.price.create");
        }
        finally
        {
            await probe.StopAsync();
        }
    }

    [Fact]
    public async Task Entity_supplier_onboarding_and_customer_links_are_audited_in_the_same_unit_of_work()
    {
        var (probe, audited) = await ProbeAsync();
        try
        {
            using var entity = fixture.CreateEntityFactory();
            using var admin = entity.CreateClient();
            admin.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName,
                fixture.MintInternalClaims(_actor, Roles.Admin, tenantId: _tenantId.ToString()));

            var create = await admin.PostAsJsonAsync("/entities",
                new { tenantId = _tenantId, type = 2, legalName = $"Audit Pty {Guid.NewGuid():N}"[..30] });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var entityId = (await create.Content.ReadFromJsonAsync<IdDto>())!.Id;

            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/entities/{entityId}/suppliers", null)).StatusCode);
            await WaitForAsync(audited, "supplier.onboarding.start", entityId.ToString());
            // Starting again is idempotent (nothing changed) and records no second entry.
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/entities/{entityId}/suppliers", null)).StatusCode);

            var customer = Guid.CreateVersion7();
            var link = await admin.PostAsJsonAsync($"/entities/{entityId}/customer-links?tenantId={_tenantId}",
                new { customerPrincipalId = customer, role = 1 });
            Assert.Equal(HttpStatusCode.Created, link.StatusCode);
            var linkId = (await link.Content.ReadFromJsonAsync<IdDto>())!.Id;
            await WaitForAsync(audited, "entity.customer_link.create", linkId.ToString());
            // The same link again is refused and records nothing.
            Assert.False((await admin.PostAsJsonAsync($"/entities/{entityId}/customer-links?tenantId={_tenantId}",
                new { customerPrincipalId = customer, role = 1 })).IsSuccessStatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/entities/customer-links/{linkId}/unlink?tenantId={_tenantId}", null)).StatusCode);
            await WaitForAsync(audited, "entity.customer_link.end", linkId.ToString());

            await Task.Delay(1500);
            Assert.Single(audited, a => a.Action == "supplier.onboarding.start");
            Assert.Single(audited, a => a.Action == "entity.customer_link.create");

            // The same entries sit in Entity's own hash chain, committed with the change.
            using var scope = entity.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<EntityDbContext>();
            var local = await db.RunInTenantScopeAsync(TenantContext.ForTenant(_tenantId),
                () => db.AuditEntries.AsNoTracking().Select(a => a.Action).ToListAsync());
            Assert.Single(local, a => a == "supplier.onboarding.start");
            Assert.Single(local, a => a == "entity.customer_link.create");
            Assert.Single(local, a => a == "entity.customer_link.end");
        }
        finally
        {
            await probe.StopAsync();
        }
    }

    private sealed record IdDto(Guid Id);
}
