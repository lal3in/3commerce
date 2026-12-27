using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Usage.Domain;
using ThreeCommerce.Usage.Infrastructure;
using ThreeCommerce.Usage.Infrastructure.Consumers;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit E2 (messaging F5, ADR-0095): usage metering stays right when writers of one balance run at once, on real Postgres
/// with the real migrations, the EF bus outbox and the consumer outbox (REPEATABLE READ + retry, as <c>AddServiceBus</c>).
/// <list type="bullet">
/// <item>Concurrent records for one customer and meter all count (none lost), and the allowance cap holds.</item>
/// <item>A reference recorded twice at once counts once — on the same balance (the lock + re-check) and on another of the
/// tenant's balances (the unique index, answered idempotently).</item>
/// <item>A record racing the period close lands wholly before it (billed with it) or wholly after it (in the new period); a
/// second close that raced the first bills nothing more.</item>
/// <item>Payments' charge outcome (the consumer) racing a record keeps both changes to the prepaid credit.</item>
/// <item>The migration that makes the reference unique re-references existing duplicates instead of failing.</item>
/// </list>
/// The races are made deterministic: a <see cref="SaveGate"/> holds the first writer at its save (every check done) until
/// Postgres shows the second one waiting on a lock — or, without the lock, until the second one has finished — so a lost
/// update would surface every run (the negative control without the lock fails the gated cases).
/// </summary>
[Trait("Category", "Integration")]
public class UsageMeteringConcurrencyTests(UsageMeteringConcurrencyTests.PostgresFixture pg)
    : IClassFixture<UsageMeteringConcurrencyTests.PostgresFixture>
{
    private const string Email = "meter@example.com";

    [Fact]
    public async Task Two_records_held_against_each_other_both_count()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Token, 1_000, true, 1, "AUD", null, default));

        var (held, other) = await run.RaceAsync(
            s => s.RecordAsync(tenant, Email, MeterType.Token, 3, null, default),
            s => s.RecordAsync(tenant, Email, MeterType.Token, 4, null, default));

        Assert.Null(held);
        Assert.Null(other);
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(7, balance.UsedQuantity);
        Assert.Equal(7, await run.RecordedQuantityAsync(balance.Id));
    }

    [Fact]
    public async Task Many_concurrent_records_give_the_exact_total()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Request, 1_000_000, true, 1, "AUD", null, default));

        // 25 requests at once, each on its own connection; quantities 1..25 (sum 325).
        await Task.WhenAll(Enumerable.Range(1, 25).Select(q =>
            Task.Run(() => run.UseAsync(s => s.RecordAsync(tenant, Email, MeterType.Request, q, $"burst-{q}", default)))));

        var balance = await run.BalanceAsync(tenant, Email, MeterType.Request);
        Assert.Equal(325, balance.UsedQuantity);
        Assert.Equal(325, await run.RecordedQuantityAsync(balance.Id));
    }

    [Fact]
    public async Task First_writes_for_a_new_customer_at_once_create_one_balance()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();

        // No balance yet: every request inserts one; the losers of the key race lock the winner's row instead (never a 500).
        await Task.WhenAll(Enumerable.Range(1, 10).Select(i =>
            Task.Run(() => run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.StorageGb, i * 10, true, 2, "AUD", null, default)))));

        await using var db = run.NewContext();
        var balance = await db.UsageBalances.AsNoTracking().SingleAsync(b => b.TenantId == tenant);
        Assert.Contains(balance.IncludedQuantity, Enumerable.Range(1, 10).Select(i => i * 10L)); // the last provision applied
    }

    [Fact]
    public async Task The_same_reference_recorded_twice_at_once_counts_once()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Token, 1_000, true, 1, "AUD", null, default));

        // A client retry racing its original: the second waits for the balance, then finds the reference recorded.
        var (held, other) = await run.RaceAsync(
            s => s.RecordAsync(tenant, Email, MeterType.Token, 9, "req-42", default),
            s => s.RecordAsync(tenant, Email, MeterType.Token, 9, "req-42", default));

        Assert.Null(held);
        Assert.Null(other);
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(9, balance.UsedQuantity);
        Assert.Equal(1, await run.RecordCountAsync(tenant, "req-42"));
    }

    [Fact]
    public async Task The_same_reference_on_another_balance_at_once_is_refused_by_the_index_and_answered_idempotently()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Token, 1_000, true, 1, "AUD", null, default));
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Request, 1_000, true, 1, "AUD", null, default));

        // Different balances share no row lock: only the unique (TenantId, ReferenceId) index stops the second insert. The held
        // record saves after the other committed, fails with 23505, rolls back and answers with its balance, unchanged.
        UsageBalance? heldAnswer = null;
        var (held, other) = await run.RaceAsync(
            async s => heldAnswer = await s.RecordAsync(tenant, Email, MeterType.Token, 5, "req-shared", default),
            s => s.RecordAsync(tenant, Email, MeterType.Request, 6, "req-shared", default));

        Assert.Null(held);
        Assert.Null(other);
        Assert.Equal(0, heldAnswer!.UsedQuantity);
        Assert.Equal(0, (await run.BalanceAsync(tenant, Email, MeterType.Token)).UsedQuantity);
        Assert.Equal(6, (await run.BalanceAsync(tenant, Email, MeterType.Request)).UsedQuantity);
        Assert.Equal(1, await run.RecordCountAsync(tenant, "req-shared"));
    }

    [Fact]
    public async Task The_database_refuses_a_second_record_with_one_reference()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Token, 1_000, true, 1, "AUD", null, default));
        await run.UseAsync(s => s.RecordAsync(tenant, Email, MeterType.Token, 1, "req-db", default));
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);

        await using var db = run.NewContext();
        db.UsageRecords.Add(new UsageRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            BalanceId = balance.Id,
            CustomerEmail = Email,
            Meter = MeterType.Token,
            Quantity = 1,
            ReferenceId = "req-db",
            OccurredAt = DateTimeOffset.UtcNow,
        });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);

        // A blank reference is no reference: two of them are two records.
        await run.UseAsync(s => s.RecordAsync(tenant, Email, MeterType.Token, 1, " ", default));
        await run.UseAsync(s => s.RecordAsync(tenant, Email, MeterType.Token, 1, "", default));
        Assert.Equal(3, (await run.BalanceAsync(tenant, Email, MeterType.Token)).UsedQuantity);
    }

    [Fact]
    public async Task The_allowance_cap_holds_when_two_records_race_for_the_last_units()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Token, 100, overageAllowed: false, 0, "AUD", null, default));
        await run.UseAsync(s => s.RecordAsync(tenant, Email, MeterType.Token, 95, null, default));

        var (held, other) = await run.RaceAsync(
            s => s.RecordAsync(tenant, Email, MeterType.Token, 5, null, default),
            s => s.RecordAsync(tenant, Email, MeterType.Token, 5, null, default));

        Assert.Null(held);
        Assert.IsType<UsageRuleException>(other); // decided on the committed 100, not the 95 both read before
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(100, balance.UsedQuantity);
        Assert.Equal(100, await run.RecordedQuantityAsync(balance.Id));
    }

    [Fact]
    public async Task The_allowance_cap_holds_under_a_burst()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Token, 100, overageAllowed: false, 0, "AUD", null, default));

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            try
            {
                await run.UseAsync(s => s.RecordAsync(tenant, Email, MeterType.Token, 10, null, default));
                return true;
            }
            catch (UsageRuleException)
            {
                return false;
            }
        })));

        Assert.Equal(10, outcomes.Count(accepted => accepted));
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(100, balance.UsedQuantity);
        Assert.Equal(100, await run.RecordedQuantityAsync(balance.Id));
    }

    [Fact]
    public async Task A_record_that_waits_for_the_period_close_lands_in_the_new_period()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        var balanceId = await run.EndedPeriodWithOverageAsync(tenant); // included 100, used 130, overage 5 each

        // The close holds the row (overage billed, roll done, not saved); the record waits, then counts in the new period.
        var (held, other) = await run.RaceAsync(
            s => s.CloseDuePeriodsAsync(default),
            s => s.RecordAsync(tenant, Email, MeterType.Token, 7, null, default));

        Assert.Null(held);
        Assert.Null(other);
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(7, balance.UsedQuantity);
        Assert.Equal(0, balance.BilledOverageQuantity);
        var charge = Assert.Single(await run.ChargesAsync(balanceId));
        Assert.Equal((UsageChargeKind.Overage, 30L, 150L), (charge.Kind, charge.Quantity, charge.AmountMinor));
    }

    [Fact]
    public async Task A_record_the_period_close_waits_for_is_billed_with_the_closing_period()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        var balanceId = await run.EndedPeriodWithOverageAsync(tenant);

        // The record holds the row (130 → 137, not saved); the close waits, then bills 37 units — not the 30 it would have read.
        var (held, other) = await run.RaceAsync(
            s => s.RecordAsync(tenant, Email, MeterType.Token, 7, null, default),
            s => s.CloseDuePeriodsAsync(default));

        Assert.Null(held);
        Assert.Null(other);
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(0, balance.UsedQuantity); // rolled after the record: nothing left over to bill again
        Assert.Equal(0, balance.UnbilledOverageQuantity);
        var charge = Assert.Single(await run.ChargesAsync(balanceId));
        Assert.Equal((37L, 185L), (charge.Quantity, charge.AmountMinor));
    }

    [Fact]
    public async Task Two_period_closes_at_once_bill_once_and_roll_once()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        var balanceId = await run.EndedPeriodWithOverageAsync(tenant);
        var periodEnd = (await run.BalanceAsync(tenant, Email, MeterType.Token)).PeriodEnd;

        int closedByHeld = -1, closedByOther = -1;
        var (held, other) = await run.RaceAsync(
            async s => closedByHeld = await s.CloseDuePeriodsAsync(default),
            async s => closedByOther = await s.CloseDuePeriodsAsync(default));

        Assert.Null(held);
        Assert.Null(other);
        Assert.Equal((1, 0), (closedByHeld, closedByOther)); // the second found the period already rolled
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(periodEnd!.Value, balance.PeriodStart); // rolled exactly one period
        Assert.Single(await run.ChargesAsync(balanceId));
    }

    [Fact]
    public async Task A_charge_outcome_racing_a_record_keeps_both_changes_to_the_prepaid_credit()
    {
        await using var run = await StartAsync();
        var tenant = Guid.CreateVersion7();
        await run.UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Token, 0, overageAllowed: false, 5, "AUD", null, default));
        await run.UseAsync(s => s.ConfigureAutoLoadAsync(tenant, Email, MeterType.Token, true, 10, 100, default));
        await run.UseAsync(s => s.RecordAsync(tenant, Email, MeterType.Token, 1, null, default)); // tops up: credit 100
        var balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(100, balance.PrepaidRemainingQuantity);
        var reference = balance.AutoLoadChargeReference;

        // The record holds the row (credit 100 → 95); Payments reports the top-up declined meanwhile. Its consumer (REPEATABLE
        // READ) waits on the row, then fails with 40001 and is retried on the committed 95: the reversal takes the 100 back.
        var (held, other) = await run.RaceAsync(
            s => s.RecordAsync(tenant, Email, MeterType.Token, 5, null, default),
            async _ =>
            {
                await run.Harness.Bus.Publish(new UsageChargeFailed(
                    tenant, null, Email, UsageChargeKind.AutoLoad, MeterType.Token, 100, reference, 500, "AUD",
                    ChargeFailureReason.Failed, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), null, Final: false));
                await run.ChargeStateAsync(tenant, reference, UsageChargeState.Unpaid);
            });

        Assert.Null(held);
        Assert.Null(other);
        balance = await run.BalanceAsync(tenant, Email, MeterType.Token);
        Assert.Equal(6, balance.UsedQuantity);
        Assert.Equal(0, balance.PrepaidRemainingQuantity); // 95 − 100, floored: neither the use nor the reversal was lost
        Assert.Equal(UsagePaymentHold.Unpaid, balance.PaymentHold);
    }

    [Fact]
    public async Task The_migration_re_references_existing_duplicate_references_instead_of_failing()
    {
        var cs = await pg.NewDatabaseAsync(migrate: false);
        var tenant = Guid.CreateVersion7();
        var balanceId = Guid.CreateVersion7();
        Guid first = Guid.CreateVersion7(), copy = Guid.CreateVersion7(), blank = Guid.CreateVersion7(), otherTenant = Guid.CreateVersion7();
        await using (var db = PostgresFixture.Context(cs))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261105210050_AutoLoadAwaitingPaymentMethod"); // before ADR-0095
            var t0 = DateTimeOffset.UtcNow;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO usage."UsageRecords" ("Id", "TenantId", "BalanceId", "CustomerEmail", "Meter", "Quantity", "ReferenceId", "OccurredAt")
                VALUES ({first}, {tenant}, {balanceId}, 'dup@example.com', 'Token', 3, 'req-1', {t0}),
                       ({copy}, {tenant}, {balanceId}, 'dup@example.com', 'Token', 3, 'req-1', {t0.AddSeconds(1)}),
                       ({blank}, {tenant}, {balanceId}, 'dup@example.com', 'Token', 1, '  ', {t0}),
                       ({otherTenant}, {Guid.CreateVersion7()}, {balanceId}, 'dup@example.com', 'Token', 3, 'req-1', {t0})
                """);
        }

        await using (var db = PostgresFixture.Context(cs))
        {
            await db.Database.MigrateAsync(); // builds the unique index over the old rows
            var references = await db.UsageRecords.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.ReferenceId);
            Assert.Equal("req-1", references[first]);                  // the first copy keeps the reference
            Assert.Equal($"req-1#dup-{copy}", references[copy]);       // a later copy is re-referenced, its quantity untouched
            Assert.Null(references[blank]);                            // a blank reference is none
            Assert.Equal("req-1", references[otherTenant]);            // another tenant's reference is its own
        }
    }

    private async Task<Run> StartAsync()
    {
        var cs = await pg.NewDatabaseAsync(migrate: true);
        var gate = new SaveGate();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var services = new ServiceCollection()
            .AddDbContext<UsageDbContext>(o => PostgresFixture.Configure(o, cs).AddInterceptors(gate))
            .AddSingleton<TimeProvider>(clock)
            .AddScoped<UsageService>()
            .AddLogging()
            .AddMassTransitTestHarness(x =>
            {
                // As AddServiceBus does: the bus outbox for publishes outside a consumer, the consumer outbox (REPEATABLE READ),
                // and the retry that re-runs a 40001.
                x.AddEntityFrameworkOutbox<UsageDbContext>(o =>
                {
                    o.UsePostgres();
                    o.UseBusOutbox();
                    o.LockStatementProvider = new PostgresLockStatementProvider(enableSchemaCaching: false);
                });
                x.AddConfigureEndpointsCallback((context, _, cfg) =>
                {
                    cfg.UseEntityFrameworkOutbox<UsageDbContext>(context);
                    cfg.UseMessageRetry(r => r.Incremental(5, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)));
                });
                x.AddConsumer<UsageBalanceChargeFailedConsumer>();
            })
            .BuildServiceProvider(true);
        var run = new Run(services, gate, clock, () => PostgresFixture.Context(cs));
        await run.Harness.Start();
        return run;
    }

    private sealed class Run(ServiceProvider services, SaveGate gate, MutableClock clock, Func<UsageDbContext> newContext) : IAsyncDisposable
    {
        public ITestHarness Harness { get; } = services.GetRequiredService<ITestHarness>();

        public UsageDbContext NewContext() => newContext();

        /// <summary>One request: its own scope, its own context and connection.</summary>
        public async Task<T> UseAsync<T>(Func<UsageService, Task<T>> act)
        {
            await using var scope = services.CreateAsyncScope();
            return await act(scope.ServiceProvider.GetRequiredService<UsageService>());
        }

        /// <summary>
        /// <paramref name="held"/> runs all its checks and is held at its save; <paramref name="other"/> starts; the held one is
        /// released once Postgres shows <paramref name="other"/> waiting on a lock — or, without the lock, once it finished.
        /// Returns each one's exception (null = completed).
        /// </summary>
        public async Task<(Exception? Held, Exception? Other)> RaceAsync(Func<UsageService, Task> held, Func<UsageService, Task> other)
        {
            gate.Arm();
            var first = Task.Run(() => UseAsync(async s => { await held(s); return 0; }));
            await Task.WhenAny(gate.Arrived, first);
            Assert.False(first.IsCompleted, $"The held writer finished without reaching its save: {first.Exception}");

            var second = Task.Run(() => UseAsync(async s => { await other(s); return 0; }));
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && !second.IsCompleted && !await AnyLockWaiterAsync())
            {
                await Task.Delay(50);
            }

            gate.Release();
            return (await ErrorOf(first), await ErrorOf(second));
        }

        private static async Task<Exception?> ErrorOf(Task task)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(60));
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>A balance whose 30-day period ended a day ago with 130 of 100 units used (30 overage at 5).</summary>
        public async Task<Guid> EndedPeriodWithOverageAsync(Guid tenant)
        {
            var start = clock.Now;
            await UseAsync(s => s.ProvisionAsync(tenant, Email, MeterType.Token, 100, overageAllowed: true, 5, "AUD", start.AddDays(30), default));
            await UseAsync(s => s.RecordAsync(tenant, Email, MeterType.Token, 130, null, default));
            clock.Now = start.AddDays(31);
            return (await BalanceAsync(tenant, Email, MeterType.Token)).Id;
        }

        public async Task<UsageBalance> BalanceAsync(Guid tenant, string email, MeterType meter)
        {
            await using var db = newContext();
            return await db.UsageBalances.AsNoTracking().SingleAsync(b => b.TenantId == tenant && b.CustomerEmail == email && b.Meter == meter);
        }

        public async Task<long> RecordedQuantityAsync(Guid balanceId)
        {
            await using var db = newContext();
            return await db.UsageRecords.Where(r => r.BalanceId == balanceId).SumAsync(r => r.Quantity);
        }

        public async Task<int> RecordCountAsync(Guid tenant, string reference)
        {
            await using var db = newContext();
            return await db.UsageRecords.CountAsync(r => r.TenantId == tenant && r.ReferenceId == reference);
        }

        public async Task<List<UsageCharge>> ChargesAsync(Guid balanceId)
        {
            await using var db = newContext();
            return await db.UsageCharges.AsNoTracking().Where(c => c.BalanceId == balanceId).ToListAsync();
        }

        public async Task ChargeStateAsync(Guid tenant, string reference, UsageChargeState state)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                await using var db = newContext();
                if (await db.UsageCharges.AnyAsync(c => c.TenantId == tenant && c.Reference == reference && c.State == state))
                {
                    return;
                }

                await Task.Delay(50);
            }

            var faults = (await Harness.Consumed.SelectAsync<UsageChargeFailed>(x => x.Context.Message.Reference == reference).ToListAsync())
                .Select(x => x.Exception?.ToString()).Where(x => x is not null);
            Assert.Fail($"Charge {reference} never reached {state}. Consume faults: {string.Join(" || ", faults)}");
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
            await Harness.Stop();
            await services.DisposeAsync();
        }
    }

    /// <summary>
    /// Holds the first <c>SaveChanges</c> that writes a usage balance after <see cref="Arm"/> until <see cref="Release"/> —
    /// before any SQL is sent (the outbox's own saves are never held).
    /// </summary>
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
            var writesBalance = eventData.Context?.ChangeTracker.Entries<UsageBalance>().Any(e => e.State == EntityState.Modified) == true;
            if (writesBalance && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                _arrived.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>One Postgres for the class; every test gets its own database (the period close sweeps a whole database).</summary>
    public sealed class PostgresFixture : IAsyncLifetime
    {
        private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18").WithCommand("-c", "max_connections=300").Build();
        private int _databases;

        public Task InitializeAsync() => _postgres.StartAsync();

        public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

        public async Task<string> NewDatabaseAsync(bool migrate)
        {
            var name = $"usage_e2_{Interlocked.Increment(ref _databases)}";
            await _postgres.ExecScriptAsync($"CREATE DATABASE {name};");
            var cs = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = name }.ConnectionString;
            if (migrate)
            {
                await using var db = Context(cs);
                await db.Database.MigrateAsync(); // the real migrations
            }

            return cs;
        }

        public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder options, string cs) =>
            options.UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public"));

        public static UsageDbContext Context(string cs) =>
            new((DbContextOptions<UsageDbContext>)Configure(new DbContextOptionsBuilder<UsageDbContext>(), cs).Options);
    }
}
