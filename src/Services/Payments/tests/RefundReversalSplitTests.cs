using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// ADR-0077 (audit money F12 + F3): how a refund's reversal splits into tax, shipping income and product revenue.
/// <list type="bullet">
/// <item>A refund that names its lines and shipping (an RMA) reverses exactly the tax its lines state and the shipping it
/// names — the same numbers the credit note credits — instead of pro-rating both over the whole payment.</item>
/// <item>An amount-only refund is pro-rated, as before.</item>
/// <item>The reversal that completes the payment (the last refund, or a chargeback of the rest) takes the tax and shipping
/// still standing, read from the earlier refund entries, so a payment refunded in parts nets every account to zero.</item>
/// </list>
/// </summary>
public class RefundReversalSplitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    // ---- the split itself ------------------------------------------------------------------------------

    [Fact]
    public void An_attributed_refund_reverses_its_lines_tax_and_no_shipping()
    {
        // The audit's EUR inclusive order: line 2499 (VAT 417) + shipping 499 (VAT 83) = 2998, tax 500, shipping income
        // booked net of its VAT (416). An RMA of the line used to reverse 416 of shipping and 417 of tax pro rata.
        var parts = ReversalSplit.For(2_998, 500, 416, 2_499, lineTaxMinor: 417, attributedShippingMinor: 0, final: false, ReversalSplit.Reversed.Nothing);

        Assert.Equal(new ReversalSplit.Parts(417, 0), parts);
    }

    [Fact]
    public void An_amount_only_refund_is_still_pro_rated_on_the_amount()
    {
        Assert.Equal(new ReversalSplit.Parts(417, 347), ReversalSplit.For(2_998, 500, 416, 2_499, null, null, false, ReversalSplit.Reversed.Nothing));

        // Lines whose tax is unknown (an RMA on a snapshot from before ADR-0077): tax pro-rated, the named shipping holds.
        Assert.Equal(new ReversalSplit.Parts(417, 0), ReversalSplit.For(2_998, 500, 416, 2_499, null, 0, false, ReversalSplit.Reversed.Nothing));
    }

    [Fact]
    public void The_reversal_that_completes_the_payment_takes_the_remainder()
    {
        // Tax 100 and shipping 100 on a gross of 1000, refunded as 333 + 333 + 334: pro rata gives 33 + 33 + 33 = 99 of each;
        // the last refund takes 34, so nothing stays on the tax or shipping account.
        var before = ReversalSplit.Reversed.Nothing;
        foreach (var (amount, final) in new[] { (333L, false), (333L, false), (334L, true) })
        {
            var parts = ReversalSplit.For(1_000, 100, 100, amount, null, null, final, before);
            before = new ReversalSplit.Reversed(before.TaxMinor + parts.TaxMinor, before.ShippingMinor + parts.ShippingMinor);
        }

        Assert.Equal(new ReversalSplit.Reversed(100, 100), before);
    }

    [Fact]
    public void A_reversal_never_takes_more_than_is_standing_nor_more_than_the_amount()
    {
        // Earlier refunds already took all the tax: nothing more comes off it, even when a line claims some.
        Assert.Equal(new ReversalSplit.Parts(0, 0), ReversalSplit.For(1_000, 100, 0, 200, 50, 0, false, new ReversalSplit.Reversed(100, 0)));

        // A final reversal whose standing tax + shipping exceed the amount (a sale booked before shipping income was net of
        // its VAT): the tax comes back whole, the shipping only up to what the amount leaves — never a negative revenue part.
        Assert.Equal(new ReversalSplit.Parts(83, 416), ReversalSplit.For(2_998, 500, 499, 499, null, null, true, new ReversalSplit.Reversed(417, 0)));

        Assert.Equal(new ReversalSplit.Parts(0, 0), ReversalSplit.For(1_000, 100, 100, 0, null, null, true, ReversalSplit.Reversed.Nothing));
    }

    [Fact]
    public void A_refunds_attribution_is_trusted_only_when_it_adds_up()
    {
        var line = Guid.CreateVersion7();
        RefundRequested Request(long amount, long? shipping, params RefundLine[] lines) =>
            new(Guid.CreateVersion7(), Guid.CreateVersion7(), amount, "r", "rma", Lines: lines, ShippingMinor: shipping, Kind: RefundKind.Return);

        Assert.Equal((417L, 0L), ExecuteRefundConsumer.Attribution(Request(2_499, 0, new RefundLine(line, 1, 2_499, 417))));
        Assert.Equal((null, 0L), ExecuteRefundConsumer.Attribution(Request(2_499, 0, new RefundLine(line, 1, 2_499))));        // tax unknown
        Assert.Equal((null, 0L), ExecuteRefundConsumer.Attribution(Request(2_499, 0, new RefundLine(line, 1, 2_499, 2_500)))); // impossible tax
        Assert.Equal((null, null), ExecuteRefundConsumer.Attribution(Request(2_500, 0, new RefundLine(line, 1, 2_499, 417)))); // does not add up
        Assert.Equal((null, null), ExecuteRefundConsumer.Attribution(new RefundRequested(Guid.CreateVersion7(), Guid.CreateVersion7(), 500, "r", "admin")));
    }

    // ---- through the real consumer -------------------------------------------------------------------

    [Fact]
    public async Task An_rma_refund_reverses_exactly_what_its_credit_note_credits_and_the_rest_closes_every_account()
    {
        // EUR inclusive (the audit's F12 order): line 2499 incl. VAT 417 + shipping 499 incl. VAT 83.
        var name = Db();
        var store = await SeedStoreAsync(name);
        var orderId = Guid.CreateVersion7();
        await AddOrderPaymentAsync(name, store, orderId, "pi_rma", amount: 2_998, tax: 500, shipping: 416);
        var rail = new RecordingProvider();
        await SettleAsync(name, rail, "pi_rma");

        var line = new RefundLine(Guid.CreateVersion7(), 1, 2_499, 417);
        var rma = new RefundRequested(Guid.CreateVersion7(), orderId, 2_499, "damaged", "rma", Lines: [line], ShippingMinor: 0, Kind: RefundKind.Return);
        var (completed, failed) = await RefundAsync(name, rail, rma);
        Assert.Null(failed);
        Assert.Equal([line], completed!.Lines!);

        await using (var db = NewDb(name))
        {
            var entry = await db.JournalEntries.Include(e => e.Lines).SingleAsync(e => e.Reference == rma.RefundId.ToString());

            // The credit note built from the refund's lines credits net 2082 + VAT 417 and no shipping; the ledger agrees.
            var creditNoteTax = completed.Lines!.Sum(l => l.TaxMinor!.Value);
            var creditNoteNet = completed.Lines!.Sum(l => l.AmountMinor) - creditNoteTax;
            Assert.Equal(creditNoteTax, Debit(entry, Tax(store)));
            Assert.Equal(creditNoteNet, Debit(entry, Revenue(store)));
            Assert.Equal(completed.ShippingMinor!.Value, Debit(entry, Shipping(store)));
            Assert.Equal((417L, 2_082L, 0L), (Debit(entry, Tax(store)), Debit(entry, Revenue(store)), Debit(entry, Shipping(store))));
        }

        // The shipping, refunded later as a plain amount, completes the payment and closes every account.
        var (rest, restFailed) = await RefundAsync(name, rail, new RefundRequested(Guid.CreateVersion7(), orderId, 499, "shipping", "admin"));
        Assert.Null(restFailed);
        Assert.True(rest!.FullyRefunded);
        await AssertEveryStoreAccountIsZeroAsync(name, store);
    }

    [Fact]
    public async Task A_refund_bound_to_another_tenant_reaches_no_payment_and_one_bound_to_the_payments_tenant_refunds_it()
    {
        // Audit D1 (ADR-0091): the admin endpoint and the orphan refund name the payment's tenant on the request, and the
        // consumer refunds only a payment of THAT tenant — never another tenant's payment of the same order id.
        var name = Db();
        var store = await SeedStoreAsync(name);
        var orderId = Guid.CreateVersion7();
        await AddOrderPaymentAsync(name, store, orderId, "pi_tenant", amount: 2_998, tax: 500, shipping: 416);
        var rail = new RecordingProvider();
        await SettleAsync(name, rail, "pi_tenant");

        var (none, refused) = await RefundAsync(
            name, rail, new RefundRequested(Guid.CreateVersion7(), orderId, 1_000, "cross-tenant", "admin", TenantId: Guid.CreateVersion7()));
        Assert.Null(none);
        Assert.Equal(RefundFailureReason.NoCapturedPayment, refused!.Reason);
        Assert.Empty(rail.Refunds);

        var own = new RefundRequested(Guid.CreateVersion7(), orderId, 1_000, "own tenant", "admin", TenantId: PaymentTenant);
        var (completed, failed) = await RefundAsync(name, rail, own);
        Assert.Null(failed);
        Assert.Equal(1_000, completed!.AmountMinor);
        await using var db = NewDb(name);
        Assert.Equal(PaymentTenant, (await db.Refunds.SingleAsync(r => r.Id == own.RefundId)).TenantId);
    }

    [Fact]
    public async Task Three_partial_refunds_leave_no_tax_or_shipping_standing()
    {
        var name = Db();
        var store = await SeedStoreAsync(name, inclusive: false);
        var orderId = Guid.CreateVersion7();
        await AddOrderPaymentAsync(name, store, orderId, "pi_parts", amount: 1_000, tax: 100, shipping: 100);
        var rail = new RecordingProvider();
        await SettleAsync(name, rail, "pi_parts");

        foreach (var amount in new[] { 333L, 333L, 334L })
        {
            var (_, failed) = await RefundAsync(name, rail, new RefundRequested(Guid.CreateVersion7(), orderId, amount, "r", "admin"));
            Assert.Null(failed);
        }

        await AssertEveryStoreAccountIsZeroAsync(name, store);
    }

    [Fact]
    public async Task A_chargeback_after_an_rma_takes_exactly_the_tax_and_shipping_left()
    {
        // The audit's USD tax-EXCLUSIVE order (F11): items 90148 + shipping 499 + tax 4532 (items 4507, shipping 25) = 95179.
        // A full RMA now refunds the items WITH their tax (94655); a chargeback then reverses the rest.
        var name = Db();
        var store = await SeedStoreAsync(name, inclusive: false);
        var orderId = Guid.CreateVersion7();
        await AddOrderPaymentAsync(name, store, orderId, "pi_us", amount: 95_179, tax: 4_532, shipping: 499);
        var rail = new RecordingProvider();
        await SettleAsync(name, rail, "pi_us");

        var rma = new RefundRequested(Guid.CreateVersion7(), orderId, 94_655, "return", "rma",
            Lines: [new RefundLine(Guid.CreateVersion7(), 1, 94_655, 4_507)], ShippingMinor: 0, Kind: RefundKind.Return);
        await RefundAsync(name, rail, rma);
        await using (var db = NewDb(name))
        {
            var entry = await db.JournalEntries.Include(e => e.Lines).SingleAsync(e => e.Reference == rma.RefundId.ToString());
            Assert.Equal((4_507L, 90_148L, 0L), (Debit(entry, Tax(store)), Debit(entry, Revenue(store)), Debit(entry, Shipping(store))));
        }

        await using (var db = NewDb(name))
        {
            await Processor(db, rail).ProcessAsync(Event("evt_cb_us", PaymentWebhookKind.DisputeFundsWithdrawn, "pi_us"), default);
        }

        await AssertEveryStoreAccountIsZeroAsync(name, store);
    }

    // ---- Helpers --------------------------------------------------------------------------------------

    private static string Tax(Guid store) => $"tax.store-{store:N}";

    private static string Revenue(Guid store) => $"revenue.store-{store:N}";

    private static string Shipping(Guid store) => $"shipping.store-{store:N}";

    private static long Debit(JournalEntry entry, string account) =>
        entry.Lines.Where(l => l.AccountCode == account).Sum(l => l.DebitMinor - l.CreditMinor);

    private static async Task AssertEveryStoreAccountIsZeroAsync(string name, Guid store)
    {
        await using var check = NewDb(name);
        var lines = await check.JournalLines.AsNoTracking().ToListAsync();
        foreach (var account in new[] { Tax(store), Revenue(store), Shipping(store), $"receivable.store-{store:N}" })
        {
            Assert.Equal((account, 0L), (account, lines.Where(l => l.AccountCode == account).Sum(l => l.CreditMinor - l.DebitMinor)));
        }

        var entries = await check.JournalEntries.Include(e => e.Lines).ToListAsync();
        Assert.All(entries, e => Assert.Equal(e.Lines.Sum(l => l.DebitMinor), e.Lines.Sum(l => l.CreditMinor)));
    }

    private static string Db() => $"reversal_{Guid.NewGuid():N}";

    private static PaymentsDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(name).Options);

    private static PaymentModeResolver Modes() =>
        new(PaymentTestSupport.Config(("Payments:Mode", "Sandbox")), PaymentTestSupport.Env(Environments.Development));

    private static SubscriptionService Service(PaymentsDbContext db, RecordingProvider rail) =>
        new(db, new SingleProviderRegistry(rail), Modes(), new FixedTime(Now.AddMonths(1)), new ListLogger<SubscriptionService>(), new RecordingPublisher(), new RecordingAudit());

    private static PaymentEventProcessor Processor(PaymentsDbContext db, RecordingProvider rail) =>
        new(db, new RecordingPublisher(), new NoDedupe(), new FixedTime(Now), new ListLogger<PaymentEventProcessor>(), Service(db, rail),
            UsageBilling.For(db, rail, new FixedTime(Now)), CancelledOrders.For(db));

    private static PaymentWebhookEvent Event(string id, PaymentWebhookKind kind, string intent, long fee = 0) =>
        new(id, kind, intent, 0, fee, null, ProviderDisputeId: kind >= PaymentWebhookKind.DisputeCreated ? "dp_1" : null);

    private static async Task SettleAsync(string name, RecordingProvider rail, string intent)
    {
        await using var db = NewDb(name);
        await Processor(db, rail).ProcessAsync(Event($"evt_{intent}", PaymentWebhookKind.PaymentSucceeded, intent), default);
    }

    private static async Task<Guid> SeedStoreAsync(string name, bool inclusive = true)
    {
        await using var db = NewDb(name);
        var id = Guid.CreateVersion7();
        db.StorefrontLedgerAccounts.Add(new StorefrontLedgerAccounts
        {
            StorefrontId = id,
            ReceivableAccountCode = $"receivable.store-{id:N}",
            RevenueAccountCode = Revenue(id),
            TaxAccountCode = Tax(id),
            ShippingAccountCode = Shipping(id),
            TaxRateBasisPoints = inclusive ? 2_000 : 500,
            TaxInclusive = inclusive,
            UpdatedAt = Now,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static readonly Guid PaymentTenant = Guid.Parse("0196f000-0000-7000-8000-00000000d1a1");

    private static async Task AddOrderPaymentAsync(string name, Guid store, Guid orderId, string intent, long amount, long tax, long shipping)
    {
        await using var db = NewDb(name);
        db.Payments.Add(new Payment
        {
            Id = Guid.CreateVersion7(),
            TenantId = PaymentTenant,
            OrderId = orderId,
            StorefrontId = store,
            PaymentIntentId = intent,
            AmountMinor = amount,
            TaxMinor = tax,
            ShippingMinor = shipping,
            Currency = "EUR",
            Status = PaymentStatus.Pending,
            CreatedAt = Now,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Runs <paramref name="request"/> through the real <see cref="ExecuteRefundConsumer"/> on the in-memory test harness.</summary>
    private static async Task<(RefundCompleted? Completed, RefundFailed? Failed)> RefundAsync(string name, RecordingProvider rail, RefundRequested request)
    {
        await using var services = new ServiceCollection()
            .AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase(name))
            .AddSingleton<IPaymentProviderRegistry>(new SingleProviderRegistry(rail))
            .AddSingleton(Modes())
            .AddSingleton<TimeProvider>(new FixedTime(Now.AddDays(1)))
            .AddLogging()
            .AddMassTransitTestHarness(x => x.AddConsumer<ExecuteRefundConsumer>())
            .BuildServiceProvider(true);
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(request);
            Assert.True(await harness.Consumed.Any<RefundRequested>(x => x.Context.Message.RefundId == request.RefundId));
            Assert.Null((await harness.Consumed.SelectAsync<RefundRequested>(x => x.Context.Message.RefundId == request.RefundId).First()).Exception);
            return ((await harness.Published.SelectAsync<RefundCompleted>(x => x.Context.Message.RefundId == request.RefundId).FirstOrDefault())?.Context.Message,
                (await harness.Published.SelectAsync<RefundFailed>(x => x.Context.Message.RefundId == request.RefundId).FirstOrDefault())?.Context.Message);
        }
        finally
        {
            await harness.Stop();
        }
    }
}
