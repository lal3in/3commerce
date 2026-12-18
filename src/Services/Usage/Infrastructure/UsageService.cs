using MassTransit;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Usage.Domain;

namespace ThreeCommerce.Usage.Infrastructure;

/// <summary>
/// Metered usage (mt7_4/mt7_5): provision an allowance + overage price, record append-only usage with
/// the balance kept incrementally (O(1) reads), gate access when overage is not allowed, and bill the
/// unbilled overage by charging it via the rail (UsageOverageCharge → Payments). Every overage / auto-load charge it
/// publishes is recorded (<see cref="UsageCharge"/>) and moved by Payments' outcome — settled, or declined and retried,
/// or abandoned — which reverses the optimistic auto-load credit and holds the balance's billing on failure
/// (usage_charge_failure_feedback, owner decision 2026-10-27).
/// </summary>
public sealed class UsageService(UsageDbContext db, IPublishEndpoint publisher, TimeProvider clock)
{
    public Task<UsageBalance> ProvisionAsync(
        Guid tenantId, string email, MeterType meter, long includedQuantity,
        bool overageAllowed, long overageUnitPriceMinor, string currency, DateTimeOffset? periodEnd, CancellationToken ct,
        Guid? storefrontId = null, Func<UsageBalance, CancellationToken, Task>? staged = null) =>
        InTransactionAsync(async () =>
        {
            var balance = (await LockedBalanceAsync(tenantId, email, meter, create: true, ct))!;
            balance.Provision(includedQuantity, overageAllowed, overageUnitPriceMinor, currency, periodEnd, clock.GetUtcNow(), storefrontId);
            if (staged is not null)
            {
                await staged(balance, ct); // the admin audit commits in this SaveChanges (ADR-0097)
            }

            await db.SaveChangesAsync(ct);
            return balance;
        }, ct);

    /// <summary>
    /// Record usage (mt7_4). Concurrency-safe (audit E2, ADR-0095): the balance row is locked before it is read, so concurrent
    /// records for one customer and meter queue and each one sees the last one's committed total — none is lost, and the
    /// allowance cap holds. A <paramref name="reference"/> already recorded in the tenant is a duplicate: nothing is counted and
    /// the current balance is returned. The check runs again under the lock, and the unique (TenantId, ReferenceId) index
    /// settles a duplicate recorded at the same moment on another balance (23505 → the same idempotent answer).
    /// </summary>
    public async Task<UsageBalance> RecordAsync(
        Guid tenantId, string email, MeterType meter, long quantity, string? reference, CancellationToken ct,
        Func<UsageBalance, CancellationToken, Task>? staged = null)
    {
        reference = string.IsNullOrWhiteSpace(reference) ? null : reference; // a blank reference is no reference
        if (reference is not null && await ReferenceRecordedAsync(tenantId, reference, ct))
        {
            return await DuplicateAnswerAsync(tenantId, email, meter, ct);
        }

        try
        {
            return await InTransactionAsync(async () =>
            {
                var balance = (await LockedBalanceAsync(tenantId, email, meter, create: true, ct))!;
                if (reference is not null && await ReferenceRecordedAsync(tenantId, reference, ct))
                {
                    return balance; // the same reference, recorded while this one waited for the balance
                }

                var now = clock.GetUtcNow();
                if (!balance.CanAccept(quantity))
                {
                    throw new UsageRuleException(balance.PaymentHold == UsagePaymentHold.None
                        ? "Usage allowance exhausted and overage is not permitted for this plan."
                        : "Usage allowance exhausted and further usage is on hold until an unpaid usage charge is paid.");
                }

                balance.Add(quantity, now);
                db.UsageRecords.Add(new UsageRecord
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    BalanceId = balance.Id,
                    CustomerEmail = balance.CustomerEmail,
                    Meter = meter,
                    Quantity = quantity,
                    ReferenceId = reference,
                    OccurredAt = now,
                });

                // Prepaid auto-load (jobmgr_3): usage draws down the prepaid credit and, once it reaches the
                // customer's threshold, tops up + charges off-session the moment the threshold is crossed.
                if (balance.AutoLoadEnabled)
                {
                    balance.ConsumePrepaid(quantity, now);
                    if (balance.ShouldAutoLoad())
                    {
                        await PublishAutoLoadAsync(balance, ct);
                    }
                }

                if (staged is not null)
                {
                    await staged(balance, ct); // the admin audit commits in this SaveChanges (ADR-0097)
                }

                await db.SaveChangesAsync(ct);
                return balance;
            }, ct);
        }
        catch (DbUpdateException ex) when (reference is not null && IsUniqueViolation(ex, RecordReferenceIndex))
        {
            // The same reference was recorded at the same moment on another of the tenant's balances: this one rolled back.
            db.ChangeTracker.Clear();
            return await DuplicateAnswerAsync(tenantId, email, meter, ct);
        }
    }

    private Task<bool> ReferenceRecordedAsync(Guid tenantId, string reference, CancellationToken ct) =>
        db.UsageRecords.AnyAsync(r => r.TenantId == tenantId && r.ReferenceId == reference, ct);

    /// <summary>A duplicate record's answer: the balance as it stands (a transient empty one when the customer has none).</summary>
    private async Task<UsageBalance> DuplicateAnswerAsync(Guid tenantId, string email, MeterType meter, CancellationToken ct)
    {
        var normalized = email.Trim().ToLowerInvariant();
        return await db.UsageBalances.AsNoTracking()
                .SingleOrDefaultAsync(b => b.TenantId == tenantId && b.CustomerEmail == normalized && b.Meter == meter, ct)
            ?? UsageBalance.Create(tenantId, email, meter, clock.GetUtcNow());
    }

    /// <summary>Set a customer's prepaid auto-load preferences (they choose the threshold + reload amount).</summary>
    public Task<UsageBalance> ConfigureAutoLoadAsync(
        Guid tenantId, string email, MeterType meter, bool enabled, long thresholdQuantity, long reloadQuantity, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var balance = (await LockedBalanceAsync(tenantId, email, meter, create: true, ct))!;
            balance.ConfigureAutoLoad(enabled, thresholdQuantity, reloadQuantity, clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
            return balance;
        }, ct);

    /// <summary>
    /// Daily safety net (jobmgr_3): top up every auto-load balance sitting at/below its threshold — catches
    /// a top-up missed by the event path (e.g. the threshold was lowered, or auto-load was enabled while
    /// already low). Idempotent per top-up (the charge reference carries the auto-load count).
    /// </summary>
    public async Task<int> SweepAutoLoadsAsync(CancellationToken ct)
    {
        // ShouldAutoLoad's rules, in SQL: no held balance (a declined top-up is not followed by another on the same card)
        // and none paused for want of a card (it would only be skipped — and email the customer — again; it resumes when
        // Payments reports a card, owner decision 2026-11-06).
        var due = await db.UsageBalances
            .Where(b => b.AutoLoadEnabled && b.AutoLoadReloadQuantity > 0 && b.PrepaidRemainingQuantity <= b.AutoLoadThresholdQuantity
                && b.PaymentHold == UsagePaymentHold.None && b.AutoLoadAwaitingPaymentMethodSince == null)
            .OrderBy(b => b.Id)
            .Select(b => b.Id)
            .ToListAsync(ct);

        // One short transaction per balance (audit E2, ADR-0095): the row is locked and re-read, so a usage record that topped
        // it up meanwhile is seen and no second reload is made; a record never waits for the whole sweep.
        var toppedUp = 0;
        foreach (var id in due)
        {
            toppedUp += await InTransactionAsync(async () =>
            {
                var balance = await LockedBalanceAsync(id, ct);
                if (balance is null || !balance.ShouldAutoLoad())
                {
                    return 0;
                }

                await PublishAutoLoadAsync(balance, ct);
                await db.SaveChangesAsync(ct);
                return 1;
            }, ct);
        }

        return toppedUp;
    }

    /// <summary>Credit one reload and publish the off-session charge (unless the reload is free). The caller
    /// owns SaveChanges so a sweep commits all top-ups together.</summary>
    private async Task PublishAutoLoadAsync(UsageBalance balance, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var chargeMinor = balance.ApplyAutoLoad(now);
        if (chargeMinor <= 0)
        {
            return; // free reload (no unit price) — credit only, nothing to bill
        }

        var reference = balance.AutoLoadChargeReference;
        db.UsageCharges.Add(UsageCharge.Open(
            balance.TenantId, balance.Id, reference, UsageChargeKind.AutoLoad, balance.AutoLoadReloadQuantity, chargeMinor, balance.Currency, now));
        await publisher.Publish(new UsageAutoLoadCharge(
            balance.TenantId, balance.CustomerEmail, balance.Meter, balance.AutoLoadReloadQuantity, chargeMinor, balance.Currency,
            reference, balance.StorefrontId, balance.OverageUnitPriceMinor), ct);
    }

    /// <summary>Charge the unbilled overage via the rail (mt7_5). No-op when there is nothing to bill.</summary>
    public Task<UsageBalance?> BillOverageAsync(
        Guid tenantId, Guid balanceId, CancellationToken ct, Func<UsageBalance, CancellationToken, Task>? staged = null) =>
        InTransactionAsync(async () =>
        {
            if (!await db.UsageBalances.AnyAsync(b => b.Id == balanceId && b.TenantId == tenantId, ct))
            {
                return null;
            }

            var balance = await LockedBalanceAsync(balanceId, ct);
            if (balance is not null && await BillUnbilledOverageAsync(balance, ct))
            {
                if (staged is not null)
                {
                    await staged(balance, ct); // the admin audit commits in this SaveChanges (ADR-0097)
                }

                await db.SaveChangesAsync(ct);
            }

            return balance;
        }, ct);

    /// <summary>
    /// Close every billing period whose window has ended (mt7_5 closing flow): bill any unbilled overage via
    /// the rail, then roll the balance to the next period (counters reset, window advances). Idempotent — a
    /// balance re-swept before new usage has nothing left to bill and simply keeps its rolled window.
    /// Returns how many balances were closed. Auto-run on a cron; also callable by an operator.
    /// <para>
    /// Each balance closes in its own short transaction under its row lock (audit E2, ADR-0095): a usage record racing the
    /// close lands wholly before it (billed now) or wholly after it (counted in the new period) — never lost, never billed
    /// twice — and a second close that waited for the lock finds the period already rolled and does nothing. Two runs of the
    /// job are kept apart by the job's run lock (ADR-0090); this guards the row whoever runs it.
    /// </para>
    /// </summary>
    public async Task<int> CloseDuePeriodsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var due = await db.UsageBalances
            .Where(b => b.PeriodEnd != null && b.PeriodEnd <= now)
            .OrderBy(b => b.Id)
            .Select(b => b.Id)
            .ToListAsync(ct);

        var closed = 0;
        foreach (var id in due)
        {
            closed += await InTransactionAsync(async () =>
            {
                var balance = await LockedBalanceAsync(id, ct);
                if (balance is null || !balance.IsDueForClose(now))
                {
                    return 0; // rolled by a concurrent close while this one waited
                }

                await BillUnbilledOverageAsync(balance, ct); // bill BEFORE rolling, or the overage is lost
                balance.RollToNextPeriod(now);
                await db.SaveChangesAsync(ct);
                return 1;
            }, ct);
        }

        return closed;
    }

    /// <summary>Publishes the unbilled overage charge and marks it billed. Returns whether anything was billed.
    /// The caller holds the balance's row lock and owns the SaveChanges, so the charge, the billed mark and any roll commit
    /// together.</summary>
    private async Task<bool> BillUnbilledOverageAsync(UsageBalance balance, CancellationToken ct)
    {
        var chargeMinor = balance.UnbilledOverageChargeMinor;
        if (chargeMinor <= 0)
        {
            return false;
        }

        var now = clock.GetUtcNow();
        var reference = balance.OverageChargeReference;
        db.UsageCharges.Add(UsageCharge.Open(
            balance.TenantId, balance.Id, reference, UsageChargeKind.Overage, balance.UnbilledOverageQuantity, chargeMinor, balance.Currency, now));
        await publisher.Publish(new UsageOverageCharge(
            balance.TenantId, balance.CustomerEmail, balance.Meter, balance.UnbilledOverageQuantity, chargeMinor, balance.Currency,
            reference, balance.StorefrontId, balance.OverageUnitPriceMinor), ct);
        balance.MarkOverageBilled(now);
        return true;
    }

    /// <summary>
    /// Payments settled a charge (<see cref="UsageChargeSettled"/>): mark it paid; if it had been declined, re-grant the
    /// auto-load credit taken back, and release the balance's hold when nothing else is unpaid. Idempotent per reference.
    /// </summary>
    public Task ApplySettledAsync(UsageChargeSettled m, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var shelfMinor = m.UnitPriceMinor > 0 ? m.UnitPriceMinor * m.Quantity : m.GrossMinor;
            var (charge, balance) = await ChargeForAsync(m.TenantId, m.CustomerEmail, m.Meter, m.Reference, m.Kind, m.Quantity, shelfMinor, m.Currency, ct);
            if (charge is null || balance is null)
            {
                return 0;
            }

            if (charge.Settle(now) && charge.Kind == UsageChargeKind.AutoLoad)
            {
                balance.RestoreAutoLoad(charge.Quantity, now);
            }

            await RefreshHoldAsync(balance, charge, now, ct);
            await db.SaveChangesAsync(ct);
            return 1;
        }, ct);

    /// <summary>
    /// Payments could not settle a charge (<see cref="UsageChargeFailed"/>): the first failure takes back the auto-load's
    /// optimistic credit (an overage simply stays billed-but-unpaid — it is never billed twice); the balance's billing is
    /// held (Unpaid while Payments retries, Suspended once the final retry failed). Idempotent per reference.
    /// </summary>
    public Task ApplyFailedAsync(UsageChargeFailed m, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var (charge, balance) = await ChargeForAsync(m.TenantId, m.CustomerEmail, m.Meter, m.Reference, m.Kind, m.Quantity, m.AmountMinor, m.Currency, ct);
            if (charge is null || balance is null)
            {
                return 0;
            }

            if (charge.Fail(m.Reason, m.NextRetryAt, m.Final, now) && charge.Kind == UsageChargeKind.AutoLoad)
            {
                balance.ReverseAutoLoad(charge.Quantity, now);
            }

            await RefreshHoldAsync(balance, charge, now, ct);
            await db.SaveChangesAsync(ct);
            return 1;
        }, ct);

    /// <summary>
    /// Payments skipped an auto top-up — the customer has no default saved card (<see cref="UsageAutoLoadSkipped"/>, owner
    /// decision 2026-11-06): its optimistic credit is taken back once and auto-load pauses until a card is reported. Nothing
    /// is owed, so no hold. Idempotent per reference.
    /// </summary>
    public Task ApplySkippedAsync(UsageAutoLoadSkipped m, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var (charge, balance) = await ChargeForAsync(
                m.TenantId, m.CustomerEmail, m.Meter, m.Reference, UsageChargeKind.AutoLoad, m.Quantity, m.AmountMinor, m.Currency, ct);
            if (charge is null || balance is null)
            {
                return 0;
            }

            if (charge.Skip(now))
            {
                balance.ReverseAutoLoad(charge.Quantity, now);
                balance.PauseAutoLoadForPaymentMethod(m.SkippedAt, now);
            }

            await RefreshHoldAsync(balance, charge, now, ct);
            await db.SaveChangesAsync(ct);
            return 1;
        }, ct);

    /// <summary>
    /// Payments reports the customer has a default card (<see cref="CustomerPaymentMethodReady"/>): every auto-load of theirs
    /// paused for want of one resumes, and one sitting at its threshold tops up now (charged to that card). Idempotent.
    /// </summary>
    public Task ApplyPaymentMethodReadyAsync(CustomerPaymentMethodReady m, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var normalized = m.CustomerEmail.Trim().ToLowerInvariant();
            var ids = await db.UsageBalances
                .Where(b => b.TenantId == m.TenantId && b.CustomerEmail == normalized)
                .OrderBy(b => b.Id)
                .Select(b => b.Id)
                .ToListAsync(ct);
            if (ids.Count == 0)
            {
                return 0;
            }

            await UsageBalanceLock.LockAsync(db, ids, ct); // all of the customer's balances, in Id order
            foreach (var id in ids)
            {
                var balance = await LoadAsync(id, ct);
                if (balance is not null && balance.PaymentMethodReady(m.ReadyAt, now) && balance.ShouldAutoLoad())
                {
                    await PublishAutoLoadAsync(balance, ct);
                }
            }

            await db.SaveChangesAsync(ct);
            return ids.Count;
        }, ct);

    /// <summary>The recorded charge and its LOCKED balance. A charge published before charges were recorded is recorded now
    /// (Open — its credit / billed mark was applied at publish, as it is today). Null when the balance is unknown. The charge
    /// is read after the balance lock: every writer of a charge holds its balance's lock, so it is the committed state.</summary>
    private async Task<(UsageCharge? Charge, UsageBalance? Balance)> ChargeForAsync(
        Guid tenantId, string email, MeterType meter, string reference, UsageChargeKind kind, long quantity, long amountMinor,
        string currency, CancellationToken ct)
    {
        var balanceId = await db.UsageCharges.AsNoTracking()
                .Where(c => c.TenantId == tenantId && c.Reference == reference)
                .Select(c => (Guid?)c.BalanceId)
                .SingleOrDefaultAsync(ct)
            ?? await BalanceIdAsync(tenantId, email, meter, ct);
        var balance = balanceId is { } id ? await LockedBalanceAsync(id, ct) : null;
        if (balance is null)
        {
            return (null, null);
        }

        var charge = await db.UsageCharges.SingleOrDefaultAsync(c => c.TenantId == tenantId && c.Reference == reference, ct);
        if (charge is null)
        {
            charge = UsageCharge.Open(tenantId, balance.Id, reference, kind, quantity, amountMinor, currency, clock.GetUtcNow());
            db.UsageCharges.Add(charge);
        }

        return (charge, balance);
    }

    /// <summary>Derive the balance's hold from all its charges (<paramref name="changed"/> as it is now, the others as stored).</summary>
    private async Task RefreshHoldAsync(UsageBalance balance, UsageCharge changed, DateTimeOffset now, CancellationToken ct)
    {
        var others = await db.UsageCharges.AsNoTracking()
            .Where(c => c.BalanceId == balance.Id && c.Id != changed.Id
                && (c.State == UsageChargeState.Unpaid || c.State == UsageChargeState.Abandoned))
            .Select(c => c.State)
            .ToListAsync(ct);
        balance.SetPaymentHold(UsageCharge.HoldFor(others.Append(changed.State)), now);
    }

    public Task<List<UsageBalance>> ListBalancesAsync(Guid tenantId, string? email, CancellationToken ct)
    {
        var query = db.UsageBalances.AsNoTracking().Where(b => b.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(email))
        {
            var normalized = email.Trim().ToLowerInvariant();
            query = query.Where(b => b.CustomerEmail == normalized);
        }

        return query.OrderBy(b => b.Meter).ToListAsync(ct);
    }

    /// <summary>The unique index that makes a usage reference count once per tenant (audit E2, ADR-0095).</summary>
    internal const string RecordReferenceIndex = "IX_UsageRecords_TenantId_ReferenceId";

    /// <summary>One balance per tenant, customer and meter.</summary>
    internal const string BalanceKeyIndex = "IX_UsageBalances_TenantId_CustomerEmail_Meter";

    private Task<Guid?> BalanceIdAsync(Guid tenantId, string email, MeterType meter, CancellationToken ct)
    {
        var normalized = email.Trim().ToLowerInvariant();
        return db.UsageBalances.AsNoTracking()
            .Where(b => b.TenantId == tenantId && b.CustomerEmail == normalized && b.Meter == meter)
            .Select(b => (Guid?)b.Id)
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// The customer's balance for the meter, LOCKED for this transaction and read after the lock (audit E2, ADR-0095). With
    /// <paramref name="create"/>, a missing one is inserted now (its insert holds the row until commit; a refused record rolls
    /// it back with everything else). When another request inserts the same balance at the same moment, the loser's insert
    /// fails on the key (EF rolls back to its savepoint), and it locks the winner's row instead.
    /// </summary>
    private async Task<UsageBalance?> LockedBalanceAsync(Guid tenantId, string email, MeterType meter, bool create, CancellationToken ct)
    {
        if (await BalanceIdAsync(tenantId, email, meter, ct) is { } id)
        {
            return await LockedBalanceAsync(id, ct);
        }

        if (!create)
        {
            return null;
        }

        var balance = UsageBalance.Create(tenantId, email, meter, clock.GetUtcNow());
        db.UsageBalances.Add(balance);
        try
        {
            await db.SaveChangesAsync(ct);
            return balance;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex, BalanceKeyIndex))
        {
            db.Entry(balance).State = EntityState.Detached;
            return await BalanceIdAsync(tenantId, email, meter, ct) is { } winner
                ? await LockedBalanceAsync(winner, ct)
                : throw new InvalidOperationException("The usage balance that won the insert race is not visible.", ex);
        }
    }

    /// <summary>The balance with this id, locked for this transaction and read after the lock.</summary>
    private async Task<UsageBalance?> LockedBalanceAsync(Guid balanceId, CancellationToken ct)
    {
        await UsageBalanceLock.LockAsync(db, balanceId, ct);
        return await LoadAsync(balanceId, ct);
    }

    /// <summary>
    /// Read a balance as committed now. An instance this context already tracks is RELOADED: a tracking query would hand back
    /// the stale instance. (The context is not cleared instead: a scheduled job's run record is tracked in the same context.)
    /// </summary>
    private async Task<UsageBalance?> LoadAsync(Guid balanceId, CancellationToken ct)
    {
        var tracked = db.UsageBalances.Local.FirstOrDefault(b => b.Id == balanceId);
        if (tracked is null)
        {
            return await db.UsageBalances.SingleOrDefaultAsync(b => b.Id == balanceId, ct);
        }

        await db.Entry(tracked).ReloadAsync(ct);
        return db.Entry(tracked).State == EntityState.Detached ? null : tracked;
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a transaction, so the row locks it takes last until its changes commit. A consumer runs
    /// in the consumer outbox's transaction (REPEATABLE READ), which is used as it is; anything else (an HTTP request, a
    /// scheduled job) gets its own READ COMMITTED one. EF InMemory (unit tests) has none.
    /// </summary>
    private async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
        {
            return await work();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var result = await work();
        await transaction.CommitAsync(ct);
        return result;
    }

    private static bool IsUniqueViolation(DbUpdateException ex, string index) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg && pg.ConstraintName == index;
}
