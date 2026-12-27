using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Redis;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit E1 (money F1, F5 and the A7 lost update; ADR-0094): concurrent money movements on ONE payment cannot double-book,
/// on real Postgres with the real migrations.
/// <list type="bullet">
/// <item>Two dispute events delivered at once (Stripe sends <c>charge.dispute.created</c> and
/// <c>charge.dispute.funds_withdrawn</c> together, under distinct event ids) book ONE chargeback; the loser answers
/// <see cref="WebhookOutcome.Conflicted"/> (409) and its redelivery books nothing more. The same for a reinstatement.</item>
/// <item>The dispute references are unique in the ledger even where the payment status does not change, and the migration
/// that adds the index re-references a pre-existing duplicate instead of failing.</item>
/// <item>A dispute that raced a partial refund is not booked on the stale refunded amount.</item>
/// <item>Two refunds of one payment run through the REAL <see cref="ExecuteRefundConsumer"/> inside MassTransit's EF consumer
/// outbox (REPEATABLE READ, as in production): the second waits on the payment row lock while the first is at the provider,
/// then is applied on top (both fit) or refused cleanly (it no longer fits) — the provider is never asked twice for money the
/// payment no longer holds, and <c>RefundedMinor</c> is never lost.</item>
/// </list>
/// The races are made deterministic: a <see cref="SaveGate"/> holds the first webhook delivery at its save (all its checks
/// done) while the other commits, and the refund rail holds the first provider call until Postgres shows the second refund
/// waiting on a lock.
/// </summary>
[Trait("Category", "Integration")]
public class PaymentsConcurrencyTests : IAsyncLifetime
{
    private static readonly Guid Tenant = Guid.Parse("0196f000-0000-7000-8000-00000000e1e1");

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18").WithCommand("-c", "max_connections=200").Build();
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _connectionString = _postgres.GetConnectionString();
        await using var db = NewContext();
        await db.Database.MigrateAsync(); // the real migrations
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    [Fact]
    public async Task Two_dispute_events_delivered_at_once_book_one_chargeback()
    {
        await using var run = await StartAsync();
        var payment = await run.CapturedAsync(5_000);

        var (first, second) = await run.RaceAsync(
            Dispute("evt_dp_created", PaymentWebhookKind.DisputeCreated, payment),
            Dispute("evt_dp_withdrawn", PaymentWebhookKind.DisputeFundsWithdrawn, payment));

        // The delivery held at its save lost: it was not recorded, so the provider redelivers it.
        Assert.Equal((WebhookOutcome.Conflicted, WebhookOutcome.Processed), (first, second));
        await using (var db = NewContext())
        {
            Assert.False(await db.WebhookInbox.AnyAsync(x => x.EventId == "evt_dp_created"));
        }

        // The redelivery finds the reversal already booked and books nothing more.
        Assert.Equal(WebhookOutcome.Processed, await run.DeliverAsync(Dispute("evt_dp_created", PaymentWebhookKind.DisputeCreated, payment)));
        await using var check = NewContext();
        var chargeback = await check.JournalEntries.Include(e => e.Lines).SingleAsync(e => e.Reference == $"{payment.OrderId}:chargeback");
        Assert.Equal(5_000, chargeback.Lines.Where(l => l.AccountCode.StartsWith("cash.")).Sum(l => l.CreditMinor));
        Assert.Equal(PaymentStatus.Disputed, (await check.Payments.SingleAsync(p => p.Id == payment.Id)).Status);
        await AssertLedgerBalancesAsync(check);
    }

    [Fact]
    public async Task Two_reinstatement_events_delivered_at_once_book_one_reinstatement()
    {
        await using var run = await StartAsync();
        var payment = await run.CapturedAsync(5_000);
        Assert.Equal(WebhookOutcome.Processed, await run.DeliverAsync(Dispute("evt_ri_created", PaymentWebhookKind.DisputeCreated, payment)));

        // Stripe: charge.dispute.funds_reinstated and charge.dispute.closed (won) arrive together.
        var (first, second) = await run.RaceAsync(
            Dispute("evt_ri_reinstated", PaymentWebhookKind.DisputeFundsReinstated, payment),
            Dispute("evt_ri_won", PaymentWebhookKind.DisputeClosedWon, payment));

        Assert.Equal((WebhookOutcome.Conflicted, WebhookOutcome.Processed), (first, second));
        Assert.Equal(WebhookOutcome.Processed, await run.DeliverAsync(Dispute("evt_ri_reinstated", PaymentWebhookKind.DisputeFundsReinstated, payment)));

        await using var check = NewContext();
        Assert.Equal(1, await check.JournalEntries.CountAsync(e => e.Reference == $"{payment.OrderId}:chargeback-reinstate"));
        Assert.Equal(PaymentStatus.Succeeded, (await check.Payments.SingleAsync(p => p.Id == payment.Id)).Status);
        await AssertLedgerBalancesAsync(check);
    }

    [Fact]
    public async Task A_reinstatement_race_that_leaves_the_status_unchanged_is_stopped_by_the_unique_dispute_reference()
    {
        // The payment's status token cannot see this race: a reinstatement leaves a charged-back payment Chargeback. Only
        // the unique index stops the second copy (23505 → Conflicted).
        await using var run = await StartAsync();
        var payment = await run.CapturedAsync(5_000);
        Assert.Equal(WebhookOutcome.Processed, await run.DeliverAsync(Dispute("evt_cb_lost", PaymentWebhookKind.DisputeClosedLost, payment)));

        var (first, second) = await run.RaceAsync(
            Dispute("evt_cb_ri_1", PaymentWebhookKind.DisputeFundsReinstated, payment),
            Dispute("evt_cb_ri_2", PaymentWebhookKind.DisputeFundsReinstated, payment));

        Assert.Equal((WebhookOutcome.Conflicted, WebhookOutcome.Processed), (first, second));
        await using var check = NewContext();
        Assert.Equal(1, await check.JournalEntries.CountAsync(e => e.Reference == $"{payment.OrderId}:chargeback-reinstate"));
        Assert.Equal(PaymentStatus.Chargeback, (await check.Payments.SingleAsync(p => p.Id == payment.Id)).Status);
        await AssertLedgerBalancesAsync(check);
    }

    [Fact]
    public async Task A_second_journal_entry_with_a_dispute_reference_is_refused_by_the_database()
    {
        var reference = $"{Guid.CreateVersion7()}:chargeback";
        await using (var db = NewContext())
        {
            db.JournalEntries.Add(Entry(reference));
            await db.SaveChangesAsync();
        }

        await using var again = NewContext();
        again.JournalEntries.Add(Entry(reference));
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => again.SaveChangesAsync());
        Assert.Equal(PaymentsDbContext.DisputeReferenceIndex, Assert.IsType<PostgresException>(e.InnerException).ConstraintName);

        // Other references stay non-unique (sales, refunds, RMA COGS were not audited for reuse).
        await using var other = NewContext();
        var plain = Guid.CreateVersion7().ToString();
        other.JournalEntries.AddRange(Entry(plain), Entry(plain));
        await other.SaveChangesAsync();
    }

    [Fact]
    public async Task The_migration_re_references_a_duplicate_dispute_entry_written_before_the_fix_instead_of_failing()
    {
        // A database at the migration before this one, holding the double-posted chargeback the race used to write.
        var builder = new NpgsqlConnectionStringBuilder(_connectionString) { Database = $"payments_dup_{Guid.NewGuid():N}" };
        await using var db = new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>().UseNpgsql(builder.ConnectionString).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261216043137_WebhookSecretAccountBinding");
        var reference = $"{Guid.CreateVersion7()}:chargeback";
        var original = Entry(reference, createdAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        var copy = Entry(reference, createdAt: DateTimeOffset.UtcNow);
        db.JournalEntries.AddRange(original, copy);
        await db.SaveChangesAsync();

        await migrator.MigrateAsync();

        db.ChangeTracker.Clear();
        Assert.Equal(reference, (await db.JournalEntries.SingleAsync(e => e.Id == original.Id)).Reference);
        Assert.Equal($"{reference}#dup-{copy.Id}", (await db.JournalEntries.SingleAsync(e => e.Id == copy.Id)).Reference);
        // Amounts untouched: the copy still over-reverses, for an operator to correct with a reversing entry.
        Assert.Equal(2, await db.JournalLines.CountAsync(l => l.EntryId == copy.Id));
        await AssertLedgerBalancesAsync(db);
        // …and the index now holds.
        db.JournalEntries.Add(Entry(reference));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task A_dispute_that_raced_a_partial_refund_is_booked_on_what_the_refund_left()
    {
        await using var run = await StartAsync();
        var payment = await run.CapturedAsync(5_000);

        // The dispute reads the payment (nothing refunded yet) and is held at its save; a 1 000 refund commits meanwhile.
        run.Gate.Arm();
        var dispute = run.DeliverAsync(Dispute("evt_dp_vs_refund", PaymentWebhookKind.DisputeCreated, payment));
        await run.Gate.Arrived;
        var refund = new RefundRequested(Guid.CreateVersion7(), payment.OrderId, 1_000, "partial", "admin");
        await run.Harness.Bus.Publish(refund);
        await run.CompletedOrFailedAsync(refund.RefundId);
        Assert.NotNull(await run.CompletedAsync(refund.RefundId));
        run.Gate.Release();

        // Booked on 5 000 it would reverse the refunded 1 000 a second time: the refunded amount is a concurrency token.
        Assert.Equal(WebhookOutcome.Conflicted, await dispute);
        Assert.Equal(WebhookOutcome.Processed, await run.DeliverAsync(Dispute("evt_dp_vs_refund", PaymentWebhookKind.DisputeCreated, payment)));

        await using var check = NewContext();
        var chargeback = await check.JournalEntries.Include(e => e.Lines).SingleAsync(e => e.Reference == $"{payment.OrderId}:chargeback");
        Assert.Equal(4_000, chargeback.Lines.Where(l => l.AccountCode.StartsWith("cash.")).Sum(l => l.CreditMinor));
        var settled = await check.Payments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal((PaymentStatus.Disputed, 1_000L), (settled.Status, settled.RefundedMinor));
        await AssertLedgerBalancesAsync(check);
    }

    [Fact]
    public async Task Two_partial_refunds_that_both_fit_are_both_applied_one_after_the_other()
    {
        await using var run = await StartAsync();
        var payment = await run.CapturedAsync(5_000);
        var a = new RefundRequested(Guid.CreateVersion7(), payment.OrderId, 2_000, "a", "admin");
        var b = new RefundRequested(Guid.CreateVersion7(), payment.OrderId, 2_000, "b", "support");

        await run.RefundRaceAsync(a, b);

        Assert.NotNull(await run.CompletedAsync(a.RefundId));
        Assert.NotNull(await run.CompletedAsync(b.RefundId));
        Assert.Equal(2, run.Rail.Refunds.Count);
        Assert.Equal(
            new[] { a.RefundId.ToString(), b.RefundId.ToString() }.Order(),
            run.Rail.Refunds.Select(r => r.Key).Order());
        await using var check = NewContext();
        var settled = await check.Payments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal((PaymentStatus.Succeeded, 4_000L), (settled.Status, settled.RefundedMinor)); // no lost update
        Assert.Equal(2, await check.Refunds.CountAsync(r => r.OrderId == payment.OrderId));
        Assert.Equal(2, await check.JournalEntries.CountAsync(e => e.Reference == a.RefundId.ToString() || e.Reference == b.RefundId.ToString()));
        await AssertLedgerBalancesAsync(check);
    }

    [Fact]
    public async Task Of_two_refunds_that_no_longer_both_fit_the_second_is_refused_before_it_reaches_the_provider()
    {
        await using var run = await StartAsync();
        var payment = await run.CapturedAsync(5_000);
        var a = new RefundRequested(Guid.CreateVersion7(), payment.OrderId, 3_000, "a", "admin");
        var b = new RefundRequested(Guid.CreateVersion7(), payment.OrderId, 3_000, "b", "support");

        await run.RefundRaceAsync(a, b);

        // Exactly one provider refund (before the fix the loser had ALSO refunded at the provider, then failed its re-check).
        var executed = Assert.Single(run.Rail.Refunds);
        var winner = executed.Key == a.RefundId.ToString() ? a : b;
        var loser = winner == a ? b : a;
        Assert.NotNull(await run.CompletedAsync(winner.RefundId));
        var refused = await run.FailedAsync(loser.RefundId);
        Assert.Equal(RefundFailureReason.AmountExceedsRemaining, refused!.Reason);
        await using var check = NewContext();
        var settled = await check.Payments.SingleAsync(p => p.Id == payment.Id);
        Assert.Equal((PaymentStatus.Succeeded, 3_000L), (settled.Status, settled.RefundedMinor));
        Assert.False(await check.Refunds.AnyAsync(r => r.Id == loser.RefundId));
        Assert.False(await check.JournalEntries.AnyAsync(e => e.Reference == loser.RefundId.ToString()));
        await AssertLedgerBalancesAsync(check);
    }

    // ---- harness ----------------------------------------------------------------------------------------

    private static PaymentWebhookEvent Dispute(string eventId, PaymentWebhookKind kind, Payment payment) =>
        new(eventId, kind, payment.PaymentIntentId, payment.AmountMinor, 0, null, ProviderDisputeId: $"dp_{payment.OrderId:N}");

    /// <summary>A balanced two-line entry (cash ↔ revenue) under <paramref name="reference"/>.</summary>
    private static JournalEntry Entry(string reference, DateTimeOffset? createdAt = null)
    {
        var entry = new JournalEntry
        {
            Id = Guid.CreateVersion7(),
            Description = "test",
            Reference = reference,
            Currency = "EUR",
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
        };
        entry.Lines.Add(new JournalLine { Id = Guid.CreateVersion7(), EntryId = entry.Id, AccountCode = Accounts.RevenueSales, Currency = "EUR", DebitMinor = 100 });
        entry.Lines.Add(new JournalLine { Id = Guid.CreateVersion7(), EntryId = entry.Id, AccountCode = Accounts.CashFor("stripe"), Currency = "EUR", CreditMinor = 100 });
        return entry;
    }

    private static async Task AssertLedgerBalancesAsync(PaymentsDbContext db)
    {
        var lines = await db.JournalLines.AsNoTracking().ToListAsync();
        Assert.Equal(lines.Sum(l => l.DebitMinor), lines.Sum(l => l.CreditMinor));
        foreach (var entry in lines.GroupBy(l => l.EntryId))
        {
            Assert.Equal(entry.Sum(l => l.DebitMinor), entry.Sum(l => l.CreditMinor));
        }
    }

    private PaymentsDbContext NewContext() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseNpgsql(_connectionString).Options);

    private async Task<Run> StartAsync()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Payments:Mode"] = "Sandbox",
            ["Tenancy:DefaultTenantId"] = "00000000-0000-0000-0000-000000000001",
        }).Build();
        var modes = new PaymentModeResolver(config, new DevEnvironment());
        var rail = new GatedRail();
        var gate = new SaveGate();
        var services = new ServiceCollection()
            .AddDbContext<PaymentsDbContext>(o => o.UseNpgsql(_connectionString).AddInterceptors(gate))
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(modes)
            .AddSingleton<IPaymentProviderRegistry>(new PaymentProviderRegistry([rail], modes))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IDedupeStore, NoDedupe>()
            .AddScoped<SubscriptionService>()
            .AddScoped<UsageChargeBilling>()
            .AddScoped<CancelledOrderPayments>()
            .AddAuditRecorder("payments")
            .AddScoped<PaymentEventProcessor>()
            .AddLogging()
            .AddMassTransitTestHarness(x =>
            {
                x.AddEntityFrameworkOutbox<PaymentsDbContext>(o =>
                {
                    o.UsePostgres();
                    o.LockStatementProvider = new PostgresLockStatementProvider(enableSchemaCaching: false);
                });
                // As AddServiceBus does: the consumer outbox (REPEATABLE READ), then the retry that re-runs a 40001.
                x.AddConfigureEndpointsCallback((context, _, cfg) =>
                {
                    cfg.UseEntityFrameworkOutbox<PaymentsDbContext>(context);
                    cfg.UseMessageRetry(r => r.Incremental(5, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)));
                });
                x.AddConsumer<ExecuteRefundConsumer>();
                x.AddConsumer<RefundOutcomeSink>();
            })
            .BuildServiceProvider(true);
        var run = new Run(services, rail, gate, NewContext);
        await run.Harness.Start();
        return run;
    }

    private sealed class Run(ServiceProvider services, GatedRail rail, SaveGate gate, Func<PaymentsDbContext> newContext) : IAsyncDisposable
    {
        public ITestHarness Harness { get; } = services.GetRequiredService<ITestHarness>();
        public GatedRail Rail => rail;
        public SaveGate Gate => gate;

        /// <summary>A 5 000-style captured order payment of <see cref="Tenant"/>, booked by its success webhook.</summary>
        public async Task<Payment> CapturedAsync(long amount)
        {
            var orderId = Guid.CreateVersion7();
            var payment = new Payment
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                OrderId = orderId,
                PaymentIntentId = $"pi_e1_{orderId:N}",
                AmountMinor = amount,
                TaxMinor = 455,
                Currency = "EUR",
                Status = PaymentStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await using (var db = newContext())
            {
                db.Payments.Add(payment);
                await db.SaveChangesAsync();
            }

            Assert.Equal(WebhookOutcome.Processed, await DeliverAsync(
                new PaymentWebhookEvent($"evt_ok_{orderId:N}", PaymentWebhookKind.PaymentSucceeded, payment.PaymentIntentId, amount, 0, null)));
            return payment;
        }

        /// <summary>One provider delivery, as the endpoint does it: its own scope, its own connection.</summary>
        public async Task<WebhookOutcome> DeliverAsync(PaymentWebhookEvent ev)
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<PaymentEventProcessor>().ProcessAsync(ev, default);
        }

        /// <summary>
        /// <paramref name="first"/> runs all its checks and is held at its save; <paramref name="second"/> runs to its commit;
        /// then <paramref name="first"/> saves. Returns both outcomes.
        /// </summary>
        public async Task<(WebhookOutcome First, WebhookOutcome Second)> RaceAsync(PaymentWebhookEvent first, PaymentWebhookEvent second)
        {
            gate.Arm();
            var held = DeliverAsync(first);
            await gate.Arrived;
            var other = await DeliverAsync(second);
            gate.Release();
            return (await held, other);
        }

        /// <summary>
        /// Publishes both refunds; the first to reach the provider is held there until Postgres shows the other one waiting
        /// on a lock (the payment row) — or, without the lock, until the other one reaches the provider too.
        /// </summary>
        public async Task RefundRaceAsync(RefundRequested a, RefundRequested b)
        {
            rail.HoldFirst();
            await Harness.Bus.Publish(a);
            await Harness.Bus.Publish(b);
            await rail.FirstArrived.WaitAsync(TimeSpan.FromSeconds(30));
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline && rail.Calls < 2 && !await AnyLockWaiterAsync())
            {
                await Task.Delay(50);
            }

            rail.ReleaseFirst();
            Assert.True(await Harness.Consumed.Any<RefundRequested>(x => x.Context.Message.RefundId == a.RefundId));
            Assert.True(await Harness.Consumed.Any<RefundRequested>(x => x.Context.Message.RefundId == b.RefundId));
            await CompletedOrFailedAsync(a.RefundId);
            await CompletedOrFailedAsync(b.RefundId);
        }

        // The refund consumer publishes through its EF consumer outbox, whose delivery the harness's publish observer does not
        // see: the outcomes are observed where they arrive, at RefundOutcomeSink.
        public async Task<RefundCompleted?> CompletedAsync(Guid refundId) =>
            await Harness.Consumed.Any<RefundCompleted>(x => x.Context.Message.RefundId == refundId)
                ? (await Harness.Consumed.SelectAsync<RefundCompleted>(x => x.Context.Message.RefundId == refundId).First()).Context.Message
                : null;

        public async Task<RefundFailed?> FailedAsync(Guid refundId) =>
            await Harness.Consumed.Any<RefundFailed>(x => x.Context.Message.RefundId == refundId)
                ? (await Harness.Consumed.SelectAsync<RefundFailed>(x => x.Context.Message.RefundId == refundId).First()).Context.Message
                : null;

        public async Task CompletedOrFailedAsync(Guid refundId)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                if ((await Harness.Consumed.Any<RefundCompleted>(x => x.Context.Message.RefundId == refundId))
                    || (await Harness.Consumed.Any<RefundFailed>(x => x.Context.Message.RefundId == refundId)))
                {
                    return;
                }

                await Task.Delay(50);
            }

            var faults = (await Harness.Consumed.SelectAsync<RefundRequested>(x => x.Context.Message.RefundId == refundId).ToListAsync())
                .Select(x => x.Exception?.ToString()).Where(x => x is not null);
            Assert.Fail($"Refund {refundId} reached no outcome. Consume faults: {string.Join(" || ", faults)}");
        }

        private async Task<bool> AnyLockWaiterAsync()
        {
            await using var db = newContext();
            return await db.Database.SqlQuery<int>(
                    $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()")
                .SingleAsync() > 0;
        }

        public async ValueTask DisposeAsync()
        {
            gate.Release();
            rail.ReleaseFirst();
            await Harness.Stop();
            await services.DisposeAsync();
        }
    }

    /// <summary>Holds the first <c>SaveChanges</c> after <see cref="Arm"/> until <see cref="Release"/> — before any SQL is sent.</summary>
    private sealed class SaveGate : SaveChangesInterceptor
    {
        private int _armed;
        private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Arrived => _arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Arm()
        {
            _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _armed, 1);
        }

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _arrived.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }

    /// <summary>A card rail that records refunds and can hold the first refund call (the money is "at the provider").</summary>
    private sealed class GatedRail : IPaymentProvider
    {
        private readonly object _sync = new();
        private TaskCompletionSource? _hold;
        private TaskCompletionSource _firstArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<(string Intent, long AmountMinor, string Key)> _refunds = [];

        public string ProviderKey => "stripe";
        public Task FirstArrived => _firstArrived.Task;
        public int Calls { get { lock (_sync) { return _refunds.Count; } } }
        public IReadOnlyList<(string Intent, long AmountMinor, string Key)> Refunds { get { lock (_sync) { return [.. _refunds]; } } }

        public void HoldFirst()
        {
            _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _firstArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseFirst() => _hold?.TrySetResult();

        public async Task<ProviderRefundResult> RefundAsync(string paymentIntentId, long amountMinor, string idempotencyKey, CancellationToken ct)
        {
            bool first;
            lock (_sync)
            {
                // A retried call under the same key is the provider's idempotent replay, not a second refund.
                if (_refunds.Any(r => r.Key == idempotencyKey))
                {
                    return new ProviderRefundResult($"re_{idempotencyKey}", true);
                }

                _refunds.Add((paymentIntentId, amountMinor, idempotencyKey));
                first = _refunds.Count == 1;
            }

            if (first && _hold is { } hold)
            {
                _firstArrived.TrySetResult();
                await hold.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }

            return new ProviderRefundResult($"re_{idempotencyKey}", true);
        }

        public Task<PaymentResponse> AuthorizeAsync(PaymentRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreateCustomerAsync(Guid userId, string email, CancellationToken ct) => throw new NotSupportedException();
        public Task<SetupIntentResult> CreateSetupIntentAsync(string providerCustomerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SavedPaymentMethodDetails> GetPaymentMethodAsync(string providerPaymentMethodId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProviderCancelResult> CancelAsync(string paymentIntentId, string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();
        public PaymentWebhookEvent? ParseWebhook(string payload, string signatureHeader, IReadOnlyList<string> secrets) => null;
    }

    /// <summary>Where the refund outcomes are observed (see <see cref="Run.CompletedAsync"/>).</summary>
    private sealed class RefundOutcomeSink : IConsumer<RefundCompleted>, IConsumer<RefundFailed>
    {
        public Task Consume(ConsumeContext<RefundCompleted> context) => Task.CompletedTask;
        public Task Consume(ConsumeContext<RefundFailed> context) => Task.CompletedTask;
    }

    /// <summary>No Redis fast-path: the Postgres WebhookInbox is the exactly-once guarantee under test.</summary>
    private sealed class NoDedupe : IDedupeStore
    {
        public Task<bool> IsProcessedAsync(string key, CancellationToken ct) => Task.FromResult(false);
        public Task MarkProcessedAsync(string key, TimeSpan ttl, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class DevEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
