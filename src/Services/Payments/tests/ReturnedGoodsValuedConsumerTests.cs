using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// The RMA COGS correction (<see cref="ReturnedGoodsValuedConsumer"/>) had no test (audit E15). Ordering reports the
/// returned goods at GROSS supplier cost; Payments corrects the NET supplier payable it accrued for the order:
/// a restock reverses it (Dr supplier payable / Cr COGS), a storage disposition reclasses it to a write-off
/// (Dr write-offs / Cr COGS), in proportion to the share of gross returned and never more than was accrued, on the
/// storefront's own accounts. No accrual → nothing posted. A redelivery posts once; a disposition edit (next revision)
/// reverses the previous posting before applying the new one. Every entry balances.
/// </summary>
public sealed class ReturnedGoodsValuedConsumerTests
{
    private const int Restock = 1;
    private const int Storage = 2;
    private static readonly Guid Tenant = Guid.Parse("0196f000-0000-7000-8000-00000000e15a");
    private static readonly Guid Store = Guid.Parse("0196f000-0000-7000-8000-00000000e15b");

    [Fact]
    public async Task A_full_restock_reverses_exactly_the_net_accrued_on_the_store_accounts()
    {
        await using var flow = await Flow.StartAsync();
        var order = await flow.AccrueAsync(grossMinor: 10_000, netMinor: 8_500);
        var rma = Guid.CreateVersion7();

        await flow.ReturnAsync(Valued(rma, order, costMinor: 10_000, Restock));

        var entry = Assert.Single(await flow.EntriesAsync());
        Assert.Equal($"{rma}:1", entry.Reference);
        AssertLines(entry, (Accounts.SupplierPayableStoreFor(Store), 8_500, 0), (Accounts.CogsStoreFor(Store), 0, 8_500));
    }

    [Fact]
    public async Task A_partial_return_reverses_its_share_and_an_over_valued_one_is_capped_at_the_accrual()
    {
        await using var flow = await Flow.StartAsync();
        var order = await flow.AccrueAsync(grossMinor: 10_000, netMinor: 8_500);

        await flow.ReturnAsync(Valued(Guid.CreateVersion7(), order, costMinor: 4_000, Restock));
        var partial = Assert.Single(await flow.EntriesAsync());
        Assert.Equal(3_400, partial.Lines.Sum(l => l.DebitMinor)); // 8 500 × 4 000 / 10 000

        var other = await flow.AccrueAsync(grossMinor: 10_000, netMinor: 8_500);
        await flow.ReturnAsync(Valued(Guid.CreateVersion7(), other, costMinor: 25_000, Restock), expectedConsumed: 2);
        var capped = (await flow.EntriesAsync()).Single(e => e.Description.Contains(other.ToString(), StringComparison.Ordinal));
        Assert.Equal(8_500, capped.Lines.Sum(l => l.DebitMinor));
    }

    [Fact]
    public async Task Storage_reclasses_cogs_to_a_write_off_and_no_accrual_posts_nothing()
    {
        await using var flow = await Flow.StartAsync();
        var order = await flow.AccrueAsync(grossMinor: 6_000, netMinor: 6_000);

        await flow.ReturnAsync(Valued(Guid.CreateVersion7(), order, costMinor: 6_000, Storage));
        AssertLines(Assert.Single(await flow.EntriesAsync()),
            (Accounts.WriteoffsStoreFor(Store), 6_000, 0), (Accounts.CogsStoreFor(Store), 0, 6_000));

        // An order nothing was accrued for (no supplier cost): the credit side would dangle, so nothing is posted.
        await flow.ReturnAsync(Valued(Guid.CreateVersion7(), Guid.CreateVersion7(), costMinor: 6_000, Restock), expectedConsumed: 2);
        Assert.Single(await flow.EntriesAsync());
    }

    [Fact]
    public async Task A_redelivery_posts_once_and_a_disposition_edit_swaps_the_previous_posting()
    {
        await using var flow = await Flow.StartAsync();
        var order = await flow.AccrueAsync(grossMinor: 10_000, netMinor: 8_000);
        var rma = Guid.CreateVersion7();

        await flow.ReturnAsync(Valued(rma, order, costMinor: 10_000, Restock));
        await flow.ReturnAsync(Valued(rma, order, costMinor: 10_000, Restock), expectedConsumed: 2); // redelivered
        Assert.Single(await flow.EntriesAsync());

        // The operator changes the disposition to storage: revision 2 undoes revision 1, then writes off.
        await flow.ReturnAsync(Valued(rma, order, costMinor: 10_000, Storage, revision: 2), expectedConsumed: 3);
        var entries = await flow.EntriesAsync();
        Assert.Equal([$"{rma}:1", $"{rma}:2", $"{rma}:2:reversal"], entries.Select(e => e.Reference).Order().ToArray());

        // Net effect = only the current disposition: supplier payable untouched, COGS 8 000 moved to write-offs.
        var net = entries.SelectMany(e => e.Lines).GroupBy(l => l.AccountCode)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.DebitMinor - l.CreditMinor));
        Assert.Equal(0, net[Accounts.SupplierPayableStoreFor(Store)]);
        Assert.Equal(-8_000, net[Accounts.CogsStoreFor(Store)]);
        Assert.Equal(8_000, net[Accounts.WriteoffsStoreFor(Store)]);
    }

    private static ReturnedGoodsValued Valued(Guid rma, Guid order, long costMinor, int kind, int revision = 1) =>
        new(rma, order, Store, Tenant, costMinor, "AUD", kind, kind == Storage ? 1 : null, revision);

    private static void AssertLines(JournalEntry entry, params (string Account, long Debit, long Credit)[] expected)
    {
        Assert.Equal(
            expected.OrderBy(e => e.Account).ToArray(),
            entry.Lines.Select(l => (l.AccountCode, l.DebitMinor, l.CreditMinor)).OrderBy(e => e.AccountCode).ToArray());
        Assert.Equal(entry.Lines.Sum(l => l.DebitMinor), entry.Lines.Sum(l => l.CreditMinor));
    }

    private sealed class Flow : IAsyncDisposable
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private ServiceProvider _services = null!;
        private ITestHarness _harness = null!;

        public static async Task<Flow> StartAsync()
        {
            var flow = new Flow();
            flow._services = new ServiceCollection()
                .AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase(flow._name))
                .AddSingleton(TimeProvider.System)
                .AddLogging()
                .AddMassTransitTestHarness(x => x.AddConsumer<ReturnedGoodsValuedConsumer>())
                .BuildServiceProvider(true);
            flow._harness = flow._services.GetRequiredService<ITestHarness>();
            await flow._harness.Start();
            return flow;
        }

        private PaymentsDbContext Db() => new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(_name).Options);

        /// <summary>The supplier payable the order's COGS accrual booked (what <see cref="OrderCostsRecognizedConsumer"/> writes).</summary>
        public async Task<Guid> AccrueAsync(long grossMinor, long netMinor)
        {
            var order = Guid.CreateVersion7();
            await using var db = Db();
            db.SupplierPayables.Add(new SupplierPayable
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                SupplierEntityId = Guid.CreateVersion7(),
                OrderId = order,
                GrossMinor = grossMinor,
                CommissionMinor = grossMinor - netMinor,
                NetPayableMinor = netMinor,
                Currency = "AUD",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            return order;
        }

        /// <summary>Publishes and waits until the consumer has consumed <paramref name="expectedConsumed"/> messages in total.</summary>
        public async Task ReturnAsync(ReturnedGoodsValued message, int expectedConsumed = 1)
        {
            await _harness.Bus.Publish(message);
            var consumer = _harness.GetConsumerHarness<ReturnedGoodsValuedConsumer>();
            for (var i = 0; i < 200 && (await consumer.Consumed.SelectAsync<ReturnedGoodsValued>().Count()) < expectedConsumed; i++)
            {
                await Task.Delay(25);
            }

            Assert.Equal(expectedConsumed, (await consumer.Consumed.SelectAsync<ReturnedGoodsValued>().Count()));
            Assert.False(await _harness.Published.Any<Fault<ReturnedGoodsValued>>(), "the consumer faulted");
        }

        public async Task<List<JournalEntry>> EntriesAsync()
        {
            await using var db = Db();
            return await db.JournalEntries.Include(e => e.Lines).AsNoTracking().ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _harness.Stop();
            await _services.DisposeAsync();
        }
    }
}
