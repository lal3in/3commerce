using System.Collections.Concurrent;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Domain.Xero;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Xero;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// The per-refund Xero posting (<see cref="RefundPostingConsumer"/>, ADR-0017) had no test (audit E15). A completed
/// refund is sent to Xero as ONE balanced manual journal built from that refund's own ledger lines (debit positive,
/// credit negative, major units), recorded as a Posted sync run under <c>refund:{id}</c>; a redelivery posts nothing
/// more. A Xero failure never fails the refund: it is recorded as a Failed run with the error.
/// </summary>
public sealed class RefundPostingConsumerTests
{
    [Fact]
    public async Task A_completed_refund_posts_its_own_ledger_lines_to_xero_once()
    {
        await using var flow = await Flow.StartAsync();
        var refund = Guid.CreateVersion7();
        await flow.BookAsync(refund.ToString(), ("revenue.sales", 1_000, 0), ("tax.gst", 100, 0), ("cash.stripe", 0, 1_100));
        await flow.BookAsync(Guid.CreateVersion7().ToString(), ("revenue.sales", 0, 9_999), ("cash.stripe", 9_999, 0)); // another entry

        await flow.CompleteAsync(new RefundCompleted(refund, Guid.CreateVersion7(), 1_100));

        var journal = Assert.Single(flow.Xero.Posted);
        Assert.True(journal.IsBalanced);
        Assert.Equal(
            [("cash.stripe", -11.00m), ("revenue.sales", 10.00m), ("tax.gst", 1.00m)],
            journal.Lines.Select(l => (l.AccountCode, l.LineAmount)).OrderBy(l => l.AccountCode).ToArray());
        var run = Assert.Single(await flow.RunsAsync());
        Assert.Equal(($"refund:{refund}", SyncRunStatus.Posted, "xero-1"), (run.Reference, run.Status, run.XeroJournalId));

        await flow.CompleteAsync(new RefundCompleted(refund, Guid.CreateVersion7(), 1_100), expectedConsumed: 2); // redelivered
        Assert.Single(flow.Xero.Posted);
        Assert.Single(await flow.RunsAsync());
    }

    [Fact]
    public async Task A_xero_failure_is_recorded_and_never_fails_the_refund()
    {
        await using var flow = await Flow.StartAsync();
        flow.Xero.FailWith = "Xero is down";
        var refund = Guid.CreateVersion7();
        await flow.BookAsync(refund.ToString(), ("revenue.sales", 500, 0), ("cash.stripe", 0, 500));

        await flow.CompleteAsync(new RefundCompleted(refund, Guid.CreateVersion7(), 500));

        var run = Assert.Single(await flow.RunsAsync());
        Assert.Equal((SyncRunStatus.Failed, "Xero is down"), (run.Status, run.Error));
    }

    private sealed class FakeXero : IXeroClient
    {
        public ConcurrentQueue<XeroManualJournal> Posted { get; } = new();

        public string? FailWith { get; set; }

        public Task<string> PostManualJournalAsync(XeroManualJournal journal, CancellationToken ct)
        {
            if (FailWith is not null)
            {
                throw new HttpRequestException(FailWith);
            }

            Posted.Enqueue(journal);
            return Task.FromResult($"xero-{Posted.Count}");
        }
    }

    private sealed class Flow : IAsyncDisposable
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private ServiceProvider _services = null!;
        private ITestHarness _harness = null!;

        public FakeXero Xero { get; } = new();

        public static async Task<Flow> StartAsync()
        {
            var flow = new Flow();
            flow._services = new ServiceCollection()
                .AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase(flow._name))
                .AddSingleton(TimeProvider.System)
                .AddSingleton<IXeroClient>(flow.Xero)
                .AddLogging()
                .AddMassTransitTestHarness(x => x.AddConsumer<RefundPostingConsumer>())
                .BuildServiceProvider(true);
            flow._harness = flow._services.GetRequiredService<ITestHarness>();
            await flow._harness.Start();
            return flow;
        }

        private PaymentsDbContext Db() => new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(_name).Options);

        public async Task BookAsync(string reference, params (string Account, long Debit, long Credit)[] lines)
        {
            await using var db = Db();
            var entry = new JournalEntry { Id = Guid.CreateVersion7(), Description = "test", Reference = reference, Currency = "AUD", CreatedAt = DateTimeOffset.UtcNow };
            entry.Lines.AddRange(lines.Select(l => new JournalLine
            {
                Id = Guid.CreateVersion7(),
                EntryId = entry.Id,
                AccountCode = l.Account,
                Currency = "AUD",
                DebitMinor = l.Debit,
                CreditMinor = l.Credit,
            }));
            db.JournalEntries.Add(entry);
            await db.SaveChangesAsync();
        }

        /// <summary>Publishes and waits until <paramref name="expectedConsumed"/> refunds were consumed in total.</summary>
        public async Task CompleteAsync(RefundCompleted message, int expectedConsumed = 1)
        {
            await _harness.Bus.Publish(message);
            for (var i = 0; i < 200 && (await _harness.Consumed.SelectAsync<RefundCompleted>().Count()) < expectedConsumed; i++)
            {
                await Task.Delay(25);
            }

            Assert.Equal(expectedConsumed, (await _harness.Consumed.SelectAsync<RefundCompleted>().Count()));
            Assert.False(await _harness.Published.Any<Fault<RefundCompleted>>(), "the consumer faulted");
        }

        public async Task<List<SyncRun>> RunsAsync()
        {
            await using var db = Db();
            return await db.Set<SyncRun>().AsNoTracking().ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _harness.Stop();
            await _services.DisposeAsync();
        }
    }
}
