using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.Fulfillment.Domain.Carriers;
using ThreeCommerce.Fulfillment.Domain.Dropship;
using ThreeCommerce.Fulfillment.Infrastructure;
using ThreeCommerce.Fulfillment.Infrastructure.Dropship;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// audit money F16: the supplier call happens AFTER the Pending SupplierOrder row commits, under an idempotency key of
/// (order, supplier). A redelivery after a late failure (the caller's transaction rolled back, or the result was never
/// recorded) resumes the row and the supplier is not asked twice for a different order.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class DropshipRedeliveryTests(Phase4Fixture fixture)
{
    private sealed class CountingProvider(bool failFirst) : ISupplierOrderProvider
    {
        private readonly FakeSupplierOrderProvider _inner = new();
        public int Calls { get; private set; }
        public List<string?> Keys { get; } = [];
        public string Key => "counting";

        public Task<SupplierOrderResult> SubmitAsync(SupplierOrderRequest request, CancellationToken ct)
        {
            Calls++;
            Keys.Add(request.IdempotencyKey);
            if (failFirst && Calls == 1)
            {
                throw new InvalidOperationException("supplier timeout");
            }

            return _inner.SubmitAsync(request, ct);
        }
    }

    private SupplierOrderService Service(IServiceScope scope, ISupplierOrderProvider provider) =>
        new(scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>(),
            scope.ServiceProvider.GetRequiredService<DbContextOptions<FulfillmentDbContext>>(), TimeProvider.System, provider);

    private static SupplierOrderRequest Request() =>
        new(Guid.NewGuid(), Guid.NewGuid(), "buyer@example.com",
            new ShipAddress("N", "1 St", "Sydney", "2000", "AU"), [new SupplierOrderItem(Guid.NewGuid(), null, "SKU", 1)]);

    [Fact]
    public async Task A_redelivery_after_a_failed_submit_resumes_the_committed_row_with_the_same_key_and_submits_once()
    {
        var tenant = Guid.NewGuid();
        var request = Request();
        var provider = new CountingProvider(failFirst: true);

        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Service(scope, provider).ForwardAsync(tenant, request, default));
        }

        using var scope2 = fixture.Fulfillment.Services.CreateScope();
        var db = scope2.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
        var pending = await db.SupplierOrders.AsNoTracking().SingleAsync(o => o.OrderId == request.OrderId);
        Assert.Equal(SupplierOrderStatus.Requested, pending.Status); // committed before the supplier call

        var resumed = await Service(scope2, provider).ForwardAsync(tenant, request, default);
        var again = await Service(scope2, provider).ForwardAsync(tenant, request, default);

        Assert.Equal(pending.Id, resumed.Id);
        Assert.Equal(SupplierOrderStatus.TrackingReceived, resumed.Status);
        Assert.Equal(resumed.Id, again.Id);
        Assert.Equal(2, provider.Calls); // the failed attempt + the resume; the third forward does not call again
        Assert.Single(provider.Keys.Distinct());
        Assert.Equal($"{request.OrderId:N}:{request.SupplierId:N}", provider.Keys[0]);
    }

    [Fact]
    public async Task The_fake_provider_honours_the_idempotency_key()
    {
        var provider = new FakeSupplierOrderProvider();
        var request = Request() with { IdempotencyKey = "k1" };
        var a = await provider.SubmitAsync(request, default);
        var b = await provider.SubmitAsync(request, default);
        Assert.Equal(a.TrackingNumber, b.TrackingNumber);
    }
}
