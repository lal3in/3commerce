using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Contracts.Tax.Facts;
using ThreeCommerce.Support.Domain;
using ThreeCommerce.Support.Infrastructure.Consumers;
using ThreeCommerce.Support.Infrastructure.Sagas;

namespace ThreeCommerce.Support.Tests;

/// <summary>
/// ADR-0077 (audit money F11): an RMA refund gives back the tax the shopper paid. On a tax-EXCLUSIVE store (US/CA sales
/// tax) the tax was added on top of every line, so a return adds the returned units' share of the line's recorded tax to
/// their value; on an inclusive store (AU GST, EU VAT) the tax is inside the price and the refund is unchanged. Each
/// refund line states the tax inside its amount, which Payments reverses and a credit note credits. The units that close a
/// line take its remaining discount and tax, so a line returned in parts gives back exactly what it was sold for.
/// </summary>
public class RmaRefundTaxTests
{
    private static readonly Guid Order = Guid.Parse("01920000-0000-7000-8000-000000000100");
    private static readonly Guid Laptop = Guid.Parse("01920000-0000-7000-8000-000000000101");
    private static readonly Guid Mouse = Guid.Parse("01920000-0000-7000-8000-000000000102");
    private static readonly Guid LaptopLine = Guid.Parse("01920000-0000-7000-8000-000000000201");
    private static readonly Guid MouseLine = Guid.Parse("01920000-0000-7000-8000-000000000202");

    // A USD store at 5 % added sales tax: laptop 1 × 85000 (tax 4250), mouse 3 × 1716 less 300 discount = 4848 (tax 242),
    // shipping 499 (tax 25). Charged 85000 + 4848 + 499 + 4517 = 94864.
    private static OrderConfirmed UsOrder(bool taxInclusive = false) => new(
        Order, Guid.CreateVersion7(), "buyer@example.com", 94_864, "USD", new ShipToInfo("B", "1 Main St", "Austin", "78701", "US"),
        [
            new OrderLineInfo(Laptop, null, null, "Laptop", 1, FulfilmentType.Warehouse, BillingMode.OneTime, 85_000, 0, LaptopLine,
                TaxCategory.Standard, 500, 85_000, 4_250),
            new OrderLineInfo(Mouse, null, null, "Mouse", 3, FulfilmentType.Warehouse, BillingMode.OneTime, 1_716, 300, MouseLine,
                TaxCategory.Standard, 500, 4_848, 242),
        ],
        NetMinor: 90_148, DiscountMinor: 300, ShippingMinor: 499, TaxMinor: 4_517, TaxInclusive: taxInclusive, TaxScheme: TaxScheme.Domestic,
        ShippingTax: new LineTaxInfo(TaxCategory.Standard, 500, 499, 25));

    [Fact]
    public void The_snapshot_records_the_orders_tenant()
    {
        // Audit D3 (ADR-0093): the tenant that binds the admin RMA queue and rides on the RMA's refund request.
        var order = UsOrder();
        Assert.Equal(order.TenantId, OrderSnapshotConsumer.Snapshot(order).TenantId);
    }

    [Fact]
    public void An_exclusive_store_full_return_gives_back_each_line_with_its_added_tax()
    {
        var snapshot = OrderSnapshotConsumer.Snapshot(UsOrder());

        Assert.False(snapshot.TaxInclusive);
        Assert.Equal([4_250L, 242L], snapshot.Lines.Select(l => l.TaxMinor!.Value));

        var laptop = snapshot.Refund(snapshot.Lines[0], 1);
        var mice = snapshot.Refund(snapshot.Lines[1], 3);

        Assert.Equal(new LineRefund(1, 0, 4_250, 89_250), laptop);
        Assert.Equal(new LineRefund(3, 300, 242, 5_090), mice);
        // The whole order less its shipping (499 + its 25 tax) — what the shopper paid for the goods.
        Assert.Equal(94_864 - 499 - 25, laptop.ValueMinor + mice.ValueMinor);
    }

    [Fact]
    public void A_partial_return_of_one_line_gives_back_that_lines_share_of_its_tax()
    {
        var snapshot = OrderSnapshotConsumer.Snapshot(UsOrder());
        var mouse = snapshot.Lines[1];

        // One of three mice: 1716 − 100 discount + 81 tax (242 / 3 = 80.67).
        Assert.Equal(new LineRefund(1, 100, 81, 1_697), snapshot.Refund(mouse, 1));
    }

    [Fact]
    public void An_inclusive_store_refund_is_unchanged_the_tax_is_inside_the_price()
    {
        var snapshot = OrderSnapshotConsumer.Snapshot(UsOrder(taxInclusive: true));

        Assert.True(snapshot.TaxInclusive);
        Assert.Equal(new LineRefund(1, 0, 4_250, 85_000), snapshot.Refund(snapshot.Lines[0], 1));
        Assert.Equal(new LineRefund(3, 300, 242, 4_848), snapshot.Refund(snapshot.Lines[1], 3));
        Assert.Equal(4_848, snapshot.Lines[1].RefundableMinor(3, taxInclusive: true));
    }

    [Fact]
    public void A_line_returned_one_unit_at_a_time_gives_back_exactly_its_whole_value()
    {
        var snapshot = OrderSnapshotConsumer.Snapshot(UsOrder());
        var mouse = snapshot.Lines[1];

        var claimed = default(LineClaim);
        var refunds = new List<LineRefund>();
        for (var i = 0; i < 3; i++)
        {
            var refund = snapshot.Refund(mouse, 1, claimed);
            refunds.Add(refund);
            claimed = new LineClaim(claimed.Quantity + refund.Quantity, claimed.DiscountMinor + refund.DiscountMinor, claimed.TaxMinor + (refund.TaxMinor ?? 0));
        }

        // 81 + 81 + 80 of tax and 100 × 3 of discount: the last unit takes the remainder, never one minor unit more or less.
        Assert.Equal([81L, 81L, 80L], refunds.Select(r => r.TaxMinor!.Value));
        Assert.Equal(snapshot.Refund(mouse, 3).ValueMinor, refunds.Sum(r => r.ValueMinor));
        Assert.Equal(LineRefund.None, snapshot.Refund(mouse, 1, claimed)); // nothing left
    }

    [Fact]
    public void A_snapshot_without_tax_facts_refunds_its_pre_tax_value_as_before()
    {
        // A pre-P5 / pre-ADR-0077 event: no tax category, so the line's tax is unknown — never "zero tax".
        var legacy = UsOrder() with
        {
            TaxScheme = TaxScheme.NotRecorded,
            Lines = [new OrderLineInfo(Mouse, null, null, "Mouse", 3, FulfilmentType.Warehouse, BillingMode.OneTime, 1_716, 300, MouseLine)],
        };
        var snapshot = OrderSnapshotConsumer.Snapshot(legacy);

        Assert.Null(snapshot.Lines[0].TaxMinor);
        Assert.Equal(new LineRefund(3, 300, null, 4_848), snapshot.Refund(snapshot.Lines[0], 3));
    }

    [Fact]
    public void The_refund_lines_state_the_tax_inside_their_amounts()
    {
        var snapshot = OrderSnapshotConsumer.Snapshot(UsOrder());
        var lines = snapshot.Lines.Select(l => RmaLine(snapshot, l, snapshot.Refund(l, l.Quantity))).ToList();
        var saga = new RmaState
        {
            CorrelationId = Guid.CreateVersion7(),
            CurrentState = "Requested",
            OrderId = Order,
            RefundId = Guid.CreateVersion7(),
            AmountMinor = lines.Sum(l => l.RefundableMinor()),
            Reason = "return",
        };

        var request = RequestRmaRefundActivity.Build(saga, lines);

        Assert.Equal([new RefundLine(LaptopLine, 1, 89_250, 4_250), new RefundLine(MouseLine, 3, 5_090, 242)], request.Lines!);
        Assert.Equal((94_340L, 0L), (request.AmountMinor, request.ShippingMinor!.Value));
    }

    [Fact]
    public void A_capped_refund_scales_each_lines_tax_with_its_amount()
    {
        var snapshot = OrderSnapshotConsumer.Snapshot(UsOrder());
        var laptop = RmaLine(snapshot, snapshot.Lines[0], snapshot.Refund(snapshot.Lines[0], 1));

        // Only half of the laptop's 89250 is still refundable: half its tax comes back with it.
        var share = Assert.Single(RmaRefundAttribution.For([laptop], 44_625)!);

        Assert.Equal(new RmaRefundLineShare(LaptopLine, 1, 44_625, 2_125), share);
    }

    private static RmaRequestLine RmaLine(OrderSnapshot snapshot, OrderSnapshotLine line, LineRefund refund) => new()
    {
        Id = Guid.CreateVersion7(),
        RmaId = Guid.Empty,
        OrderLineId = line.OrderLineId,
        ProductId = line.ProductId,
        Title = line.Title,
        Quantity = refund.Quantity,
        UnitPriceMinor = line.UnitPriceMinor,
        DiscountMinor = refund.DiscountMinor,
        TaxMinor = refund.TaxMinor,
        TaxInclusive = snapshot.TaxInclusive,
    };
}
