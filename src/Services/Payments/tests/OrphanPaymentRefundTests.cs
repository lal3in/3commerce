using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// Payments for dead orders are refunded (ADR-0076, audit A6 / money F7, decision D1). Payments consumes
/// <see cref="OrderCancelled"/>: it records the cancellation, cancels the order's open intent at its provider and voids the
/// payment (also one that never got an intent). A success that still arrives for a cancelled order is booked and then
/// refunded in full through the one refund path — the ledger shows the sale and its refund, the provider refunds once —
/// and never publishes <see cref="PaymentSucceeded"/>, so the cancelled order is not confirmed. Duplicates on either side
/// (a redelivered cancellation, a second success event) never refund twice: the refund id is derived from the payment.
/// </summary>
public class OrphanPaymentRefundTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    /// <summary>The tenant every payment here belongs to — NOT the host default, so a refund or audit entry that fell back
    /// to the default tenant would show (audit D1, ADR-0091).</summary>
    private static readonly Guid Tenant = Guid.Parse("0196f000-0000-7000-8000-00000000d1d1");

    [Fact]
    public async Task A_success_after_the_order_was_cancelled_is_booked_then_refunded_once_and_never_confirms_the_order()
    {
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddPaymentAsync(intentId: "pi_late_1");

        await flow.CancelAsync(payment.OrderId, "checkout timed out");

        // The intent was cancelled at the provider under the order's cancel key; nothing was booked yet.
        Assert.Equal(("pi_late_1", $"cancel-{payment.OrderId}"), Assert.Single(flow.Rail.Cancels));
        Assert.Equal(PaymentStatus.Voided, (await flow.PaymentAsync(payment.Id)).Status);
        Assert.Equal("checkout timed out", (await flow.Db().OrderCancellations.SingleAsync(c => c.OrderId == payment.OrderId)).Reason);
        Assert.Empty(await flow.Db().JournalEntries.ToListAsync());

        // The provider charged anyway (a late webhook): booked, then refunded in full — no PaymentSucceeded.
        var published = await flow.WebhookAsync(Succeeded("evt_late_1", "pi_late_1"));
        Assert.DoesNotContain(published, m => m is PaymentSucceeded);
        var request = Assert.Single(published.OfType<RefundRequested>());
        Assert.Equal(
            (CancelledOrderPayments.RefundIdFor(payment.Id), payment.OrderId, 5_000L, RefundKind.Cancellation, CancelledOrderPayments.RequestedBy),
            (request.RefundId, request.OrderId, request.AmountMinor, request.Kind, request.RequestedBy));
        var audit = Assert.Single(flow.Audit.Drafts);
        Assert.Equal((CancelledOrderPayments.AuditAction, payment.Id.ToString()), (audit.Action, audit.ResourceId));
        // Both are the payment's tenant, not the host default (ADR-0091).
        Assert.Equal((Tenant, Tenant), (request.TenantId, audit.TenantId));

        await flow.ExecuteAsync(request);
        Assert.Equal(Tenant, (await flow.Db().Refunds.SingleAsync(r => r.Id == request.RefundId)).TenantId);

        var settled = await flow.PaymentAsync(payment.Id);
        Assert.Equal((PaymentStatus.Refunded, 5_000L), (settled.Status, settled.RefundedMinor));
        var refund = Assert.Single(flow.Rail.Refunds);
        Assert.Equal(("pi_late_1", 5_000L, request.RefundId.ToString()), (refund.Intent, refund.AmountMinor, refund.Key));
        await AssertSaleAndRefundBalanceAsync(flow, payment.OrderId);

        // The same refund asked for again (a redelivery, or the cancellation path finding it too) executes nothing more.
        await flow.ExecuteAsync(request);
        Assert.Single(flow.Rail.Refunds);

        // A duplicate of the success (same event id, or another event id for the same intent) refunds nothing more.
        Assert.Empty(await flow.WebhookAsync(Succeeded("evt_late_1", "pi_late_1")));
        Assert.Empty(await flow.WebhookAsync(Succeeded("evt_late_1_bis", "pi_late_1")));
        // ...and neither does a redelivered cancellation.
        await flow.CancelAsync(payment.OrderId, "checkout timed out", expectedConsumed: 2);
        Assert.Single(flow.Rail.Refunds);
        Assert.Single(flow.Rail.Cancels);
        Assert.Equal(2, await flow.Db().JournalEntries.CountAsync());
    }

    [Fact]
    public async Task A_cancel_while_the_intent_is_still_open_voids_it_and_books_nothing()
    {
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddPaymentAsync(intentId: "pi_open_1");

        await flow.CancelAsync(payment.OrderId, "payment not authorized");

        Assert.Single(flow.Rail.Cancels);
        Assert.Equal(PaymentStatus.Voided, (await flow.PaymentAsync(payment.Id)).Status);
        Assert.Empty(await flow.Db().JournalEntries.ToListAsync());
        Assert.Empty(flow.Rail.Refunds);
        Assert.Empty((await flow.Harness.Published.SelectAsync<RefundRequested>().ToListAsync()));

        // The provider's own "canceled" event for it changes nothing and tells no saga anything.
        Assert.Empty(await flow.WebhookAsync(new PaymentWebhookEvent("evt_void_1", PaymentWebhookKind.PaymentVoided, "pi_open_1", 5_000, 0, "voided")));
    }

    [Fact]
    public async Task A_pending_payment_that_never_got_an_intent_is_voided_without_asking_the_provider()
    {
        // ADR-0075: the provider call threw, so the Pending row kept an empty intent id.
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddPaymentAsync(intentId: string.Empty);

        await flow.CancelAsync(payment.OrderId, "payment not authorized");

        Assert.Empty(flow.Rail.Cancels);
        Assert.Equal(PaymentStatus.Voided, (await flow.PaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task A_failed_payment_of_a_cancelled_order_has_its_intent_cancelled_so_a_retried_card_cannot_pay_it()
    {
        // A declined card leaves the intent open for another attempt (Stripe: requires_payment_method); the saga cancelled
        // the order on the PaymentFailed, so the intent must be closed too.
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddPaymentAsync(intentId: "pi_failed_1", status: PaymentStatus.Failed);

        await flow.CancelAsync(payment.OrderId, "card declined");

        Assert.Equal("pi_failed_1", Assert.Single(flow.Rail.Cancels).Intent);
        Assert.Equal(PaymentStatus.Voided, (await flow.PaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task A_payment_the_provider_could_not_cancel_any_more_is_refunded_when_its_success_arrives()
    {
        await using var flow = await Flow.StartAsync();
        flow.Rail.CancelOutcome = PaymentCancelOutcome.AlreadySucceeded;
        var payment = await flow.AddPaymentAsync(intentId: "pi_raced_1");

        await flow.CancelAsync(payment.OrderId, "checkout timed out");
        Assert.Equal(PaymentStatus.Voided, (await flow.PaymentAsync(payment.Id)).Status); // locally void: the order is gone

        var published = await flow.WebhookAsync(Succeeded("evt_raced_1", "pi_raced_1"));
        Assert.DoesNotContain(published, m => m is PaymentSucceeded);
        await flow.ExecuteAsync(Assert.Single(published.OfType<RefundRequested>()));
        Assert.Single(flow.Rail.Refunds);
        await AssertSaleAndRefundBalanceAsync(flow, payment.OrderId);
    }

    [Fact]
    public async Task A_cancellation_that_arrives_after_the_payment_succeeded_refunds_it_once_even_when_redelivered()
    {
        // The success webhook beat the cancellation into Payments: the sale is booked and PaymentSucceeded went to a saga
        // that had already finished. The cancellation refunds it — under the same derived refund id the success path uses —
        // and a redelivered cancellation finds it refunded.
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddPaymentAsync(intentId: "pi_first_1");
        var published = await flow.WebhookAsync(Succeeded("evt_first_1", "pi_first_1"));
        Assert.Single(published.OfType<PaymentSucceeded>());

        await flow.CancelAsync(payment.OrderId, "checkout timed out");
        await flow.CancelAsync(payment.OrderId, "checkout timed out", expectedConsumed: 2);

        Assert.Empty(flow.Rail.Cancels); // nothing left to cancel: it is captured
        var request = Assert.Single((await flow.Harness.Published.SelectAsync<RefundRequested>().ToListAsync())).Context.Message;
        Assert.Equal((CancelledOrderPayments.RefundIdFor(payment.Id), 5_000L), (request.RefundId, request.AmountMinor));
        Assert.Single(flow.Rail.Refunds);
        Assert.Equal(PaymentStatus.Refunded, (await flow.PaymentAsync(payment.Id)).Status);
        await AssertSaleAndRefundBalanceAsync(flow, payment.OrderId);
    }

    [Fact]
    public async Task A_failure_event_for_a_cancelled_order_tells_no_saga()
    {
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddPaymentAsync(intentId: "pi_fail_late");
        await using (var db = flow.Db())
        {
            db.OrderCancellations.Add(new OrderCancellation { OrderId = payment.OrderId, Reason = "checkout timed out", CancelledAt = T0 });
            await db.SaveChangesAsync();
        }

        var published = await flow.WebhookAsync(
            new PaymentWebhookEvent("evt_fail_late", PaymentWebhookKind.PaymentFailed, "pi_fail_late", 5_000, 0, "declined"));

        Assert.Empty(published);
        Assert.Equal(PaymentStatus.Failed, (await flow.PaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task A_success_for_an_already_refunded_payment_is_not_booked_again()
    {
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddPaymentAsync(intentId: "pi_done_1", status: PaymentStatus.Refunded);

        Assert.Empty(await flow.WebhookAsync(Succeeded("evt_stale_1", "pi_done_1")));
        Assert.Empty(await flow.Db().JournalEntries.ToListAsync());
    }

    [Fact]
    public async Task An_authorization_for_a_cancelled_order_is_refused_without_asking_the_provider()
    {
        await using var flow = await Flow.StartAsync();
        var orderId = Guid.CreateVersion7();
        await using (var db = flow.Db())
        {
            db.OrderCancellations.Add(new OrderCancellation { OrderId = orderId, Reason = "checkout timed out", CancelledAt = T0 });
            await db.SaveChangesAsync();
        }

        var fault = await flow.AuthorizeFaultAsync(new AuthorizePayment(orderId, 5_000, "EUR", orderId.ToString()));

        Assert.Contains(fault.Exceptions, e => e.ExceptionType == typeof(OrderCancelledException).FullName);
        Assert.Empty(flow.Rail.Requests);
        Assert.False(await flow.Db().Payments.AnyAsync(p => p.OrderId == orderId));
    }

    [Fact]
    public async Task A_cancellation_during_the_provider_call_cancels_the_fresh_intent()
    {
        // The order is cancelled (its Pending payment voided) while the provider is still creating the intent.
        await using var flow = await Flow.StartAsync(onAuthorize: (db, orderId) =>
        {
            var row = db.Payments.Single(p => p.OrderId == orderId);
            row.Status = PaymentStatus.Voided;
            db.SaveChanges();
        });
        var orderId = Guid.CreateVersion7();

        var fault = await flow.AuthorizeFaultAsync(new AuthorizePayment(orderId, 5_000, "EUR", orderId.ToString()));

        Assert.Contains(fault.Exceptions, e => e.ExceptionType == typeof(OrderCancelledException).FullName);
        Assert.Equal(("pi_rec_1", $"cancel-{orderId}"), Assert.Single(flow.Rail.Cancels));
        Assert.Equal("pi_rec_1", (await flow.Db().Payments.SingleAsync(p => p.OrderId == orderId)).PaymentIntentId);
    }

    [Fact]
    public void The_automatic_refund_id_is_a_stable_uuidv7_distinct_from_the_payment_id()
    {
        var paymentId = Guid.CreateVersion7();

        var refundId = CancelledOrderPayments.RefundIdFor(paymentId);

        Assert.Equal(refundId, CancelledOrderPayments.RefundIdFor(paymentId));
        Assert.NotEqual(paymentId, refundId);
        Assert.Equal(7, refundId.Version);
        Assert.Equal(paymentId.ToString()[..18], refundId.ToString()[..18]); // same timestamp + version
        Assert.Contains(refundId.ToString()[19], "89ab"); // RFC 4122 variant kept
        Assert.NotEqual(refundId, CancelledOrderPayments.RefundIdFor(Guid.CreateVersion7()));
    }

    private static async Task AssertSaleAndRefundBalanceAsync(Flow flow, Guid orderId)
    {
        await using var db = flow.Db();
        var entries = await db.JournalEntries.Include(e => e.Lines).ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, e => e.Reference == orderId.ToString()); // the sale
        Assert.All(entries, e => Assert.Equal(e.Lines.Sum(l => l.DebitMinor), e.Lines.Sum(l => l.CreditMinor)));
        // Sale + full refund: cash, tax and shipping are back where they started, and the refund's contra-revenue
        // (revenue.refunds) cancels the sale's revenue exactly.
        var lines = entries.SelectMany(e => e.Lines).ToList();
        Assert.All(
            lines.Where(l => !l.AccountCode.StartsWith("revenue.", StringComparison.Ordinal)).GroupBy(l => l.AccountCode),
            g => Assert.Equal(0, g.Sum(l => l.DebitMinor - l.CreditMinor)));
        Assert.Equal(0, lines.Where(l => l.AccountCode.StartsWith("revenue.", StringComparison.Ordinal)).Sum(l => l.DebitMinor - l.CreditMinor));
        Assert.Contains(lines, l => l.AccountCode.StartsWith("cash.", StringComparison.Ordinal) && l.DebitMinor == 5_000);
        Assert.Contains(lines, l => l.AccountCode.StartsWith("cash.", StringComparison.Ordinal) && l.CreditMinor == 5_000);
    }

    private static PaymentWebhookEvent Succeeded(string eventId, string intentId) =>
        new(eventId, PaymentWebhookKind.PaymentSucceeded, intentId, 5_000, 0, null);

    /// <summary>
    /// The real consumers (<see cref="PaymentsOrderCancelledConsumer"/>, <see cref="ExecuteRefundConsumer"/>,
    /// <see cref="AuthorizePaymentConsumer"/>) on the in-memory test harness, the real <see cref="PaymentEventProcessor"/>,
    /// one in-memory database and a recording provider.
    /// </summary>
    private sealed class Flow : IAsyncDisposable
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private ServiceProvider _services = null!;

        public RecordingProvider Rail { get; private init; } = null!;
        public RecordingAudit Audit { get; } = new();
        public ITestHarness Harness { get; private set; } = null!;

        public static async Task<Flow> StartAsync(Action<PaymentsDbContext, Guid>? onAuthorize = null)
        {
            Flow? flow = null;
            flow = new Flow
            {
                Rail = new RecordingProvider
                {
                    ProviderKey = "stripe",
                    OnAuthorize = _ =>
                    {
                        if (onAuthorize is not null)
                        {
                            using var db = flow!.Db();
                            onAuthorize(db, flow.Rail.Requests[^1].OrderId);
                        }
                    },
                },
            };
            IConfiguration config = PaymentTestSupport.Config(("Payments:Mode", "Sandbox"));
            var modes = new PaymentModeResolver(config, PaymentTestSupport.Env(Environments.Development));
            flow._services = new ServiceCollection()
                .AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase(flow._name))
                .AddSingleton(config)
                .AddSingleton(modes)
                .AddSingleton<IPaymentProviderRegistry>(new PaymentProviderRegistry([flow.Rail], modes))
                .AddSingleton<IAuditRecorder>(flow.Audit)
                .AddScoped<CancelledOrderPayments>()
                .AddSingleton(TimeProvider.System)
                .AddLogging()
                .AddMassTransitTestHarness(x =>
                {
                    x.AddConsumer<PaymentsOrderCancelledConsumer>();
                    x.AddConsumer<ExecuteRefundConsumer>();
                    x.AddConsumer<AuthorizePaymentConsumer>();
                })
                .BuildServiceProvider(true);
            flow.Harness = flow._services.GetRequiredService<ITestHarness>();
            await flow.Harness.Start();
            return flow;
        }

        public PaymentsDbContext Db() => new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(_name).Options);

        public async Task<Payment> AddPaymentAsync(string intentId, PaymentStatus status = PaymentStatus.Pending)
        {
            var payment = new Payment
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                OrderId = Guid.CreateVersion7(),
                PaymentIntentId = intentId,
                AmountMinor = 5_000,
                TaxMinor = 800,
                ShippingMinor = 499,
                Currency = "EUR",
                Status = status,
                Provider = "stripe",
                RefundedMinor = status == PaymentStatus.Refunded ? 5_000 : 0,
                CreatedAt = T0,
            };
            await using var db = Db();
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
            return payment;
        }

        public async Task<Payment> PaymentAsync(Guid id)
        {
            await using var db = Db();
            return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == id);
        }

        /// <summary>Publishes the cancellation and waits until the consumer has handled <paramref name="expectedConsumed"/> of them (and any refund it asked for).</summary>
        public async Task CancelAsync(Guid orderId, string reason, int expectedConsumed = 1)
        {
            await Harness.Bus.Publish(new OrderCancelled(orderId, reason));
            await WaitUntilAsync(async () => (await Harness.Consumed.SelectAsync<OrderCancelled>(m => m.Context.Message.OrderId == orderId).Count()) >= expectedConsumed);
            Assert.All((await Harness.Consumed.SelectAsync<OrderCancelled>(m => m.Context.Message.OrderId == orderId).ToListAsync()), m => Assert.Null(m.Exception));
            await WaitForRefundsAsync();
        }

        /// <summary>Runs one provider event through the real processor; returns what it published.</summary>
        public async Task<List<object>> WebhookAsync(PaymentWebhookEvent ev)
        {
            await using var scope = _services.CreateAsyncScope();
            await using var db = Db();
            var publisher = new RecordingPublisher();
            var rail = new RecordingProvider();
            var modes = scope.ServiceProvider.GetRequiredService<PaymentModeResolver>();
            var processor = new PaymentEventProcessor(
                db, publisher, new NoDedupe(), TimeProvider.System, new ListLogger<PaymentEventProcessor>(),
                new SubscriptionService(db, new SingleProviderRegistry(rail), modes, TimeProvider.System, new ListLogger<SubscriptionService>(), publisher, new RecordingAudit()),
                UsageBilling.For(db, rail, TimeProvider.System, publisher),
                new CancelledOrderPayments(db, publisher, Audit, new ListLogger<CancelledOrderPayments>()));
            await processor.ProcessAsync(ev, default);
            return publisher.Published.Where(m => m is not AuditEntryRecorded).ToList();
        }

        /// <summary>Executes a refund request through the real refund consumer.</summary>
        public async Task ExecuteAsync(RefundRequested request)
        {
            await Harness.Bus.Publish(request);
            await WaitUntilAsync(async () => (await Harness.Consumed.Any<RefundRequested>(m => m.Context.Message.RefundId == request.RefundId)));
            await WaitForRefundsAsync();
        }

        /// <summary>Asks for an authorization that must fault; returns the fault.</summary>
        public async Task<Fault<AuthorizePayment>> AuthorizeFaultAsync(AuthorizePayment message)
        {
            var client = Harness.GetRequestClient<AuthorizePayment>();
            var ex = await Assert.ThrowsAsync<RequestFaultException>(() => client.GetResponse<AuthorizePaymentResult>(message));
            return (Fault<AuthorizePayment>)ex.Fault!;
        }

        /// <summary>Waits until every refund request published so far has been executed or refused.</summary>
        private async Task WaitForRefundsAsync()
        {
            var requested = (await Harness.Published.SelectAsync<RefundRequested>().ToListAsync()).Select(m => m.Context.Message.RefundId).ToList();
            await WaitUntilAsync(async () =>
            {
                foreach (var id in requested)
                {
                    if (await Harness.Consumed.SelectAsync<RefundRequested>(m => m.Context.Message.RefundId == id).Count()
                        < await Harness.Published.SelectAsync<RefundRequested>(m => m.Context.Message.RefundId == id).Count())
                    {
                        return false;
                    }
                }

                return true;
            });
            Assert.All((await Harness.Consumed.SelectAsync<RefundRequested>().ToListAsync()), m => Assert.Null(m.Exception));
        }

        // The condition reads the harness through its ASYNC lists (audit E18): the synchronous Consumed/Published.Select<T>()
        // deadlocked when the harness's inactivity cancel fired while it was enumerating (it holds the list's lock while
        // waiting for that cancel callback, which itself waits for the lock) — a unit-lane run hung for 20 minutes.
        private static async Task WaitUntilAsync(Func<Task<bool>> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!await condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "timed out waiting for the harness");
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.Stop();
            await _services.DisposeAsync();
        }
    }
}
