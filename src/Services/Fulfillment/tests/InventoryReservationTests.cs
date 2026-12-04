using ThreeCommerce.Fulfillment.Domain;

namespace ThreeCommerce.Fulfillment.Tests;

public class InventoryReservationTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 24, 0, 0, 0, TimeSpan.Zero);

    private static InventoryItem Stocked(int onHand) =>
        InventoryItem.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, onHand, Now);

    [Fact]
    public void Reserve_reduces_available_and_increases_reserved()
    {
        var item = Stocked(10);
        item.Reserve(4, Now);
        Assert.Equal(4, item.QuantityReserved);
        Assert.Equal(10, item.QuantityOnHand);
        Assert.Equal(6, item.Available);
    }

    [Fact]
    public void Reserve_rejects_more_than_available_and_nonpositive()
    {
        var item = Stocked(3);
        Assert.Throws<FulfillmentRuleException>(() => item.Reserve(4, Now));
        Assert.Throws<FulfillmentRuleException>(() => item.Reserve(0, Now));
    }

    [Fact]
    public void Release_restores_available_and_clamps_at_zero()
    {
        var item = Stocked(10);
        item.Reserve(5, Now);
        item.Release(2, Now);
        Assert.Equal(3, item.QuantityReserved);
        Assert.Equal(7, item.Available);
        item.Release(100, Now); // over-release clamps
        Assert.Equal(0, item.QuantityReserved);
    }

    [Fact]
    public void ConfirmReservation_consumes_on_hand_and_drops_the_hold()
    {
        var item = Stocked(10);
        item.Reserve(3, Now);
        item.ConfirmReservation(3, Now);
        Assert.Equal(7, item.QuantityOnHand);
        Assert.Equal(0, item.QuantityReserved);
        Assert.Equal(7, item.Available);
    }

    [Fact]
    public void Confirm_never_consumes_more_than_is_held_or_on_hand()
    {
        // ADR-0078: confirming used to floor both counters at 0, shipping stock that did not exist and dropping the
        // shortfall silently. Now it refuses — a short order is held by the caller instead.
        var item = Stocked(10);
        Assert.Throws<FulfillmentRuleException>(() => item.ConfirmReservation(4, Now)); // nothing reserved

        item.Reserve(3, Now);
        item.SetOnHand(2, Now); // stock corrected below the hold
        Assert.Throws<FulfillmentRuleException>(() => item.ConfirmReservation(3, Now));
        Assert.Equal(2, item.QuantityOnHand);
        Assert.Equal(3, item.QuantityReserved);
        Assert.Equal(0, item.Available);

        item.ConfirmReservation(2, Now);
        Assert.Equal(0, item.QuantityOnHand);
        Assert.Equal(1, item.QuantityReserved);
    }

    [Fact]
    public void A_stock_reservation_ends_once_and_a_paid_order_pins_it()
    {
        var order = Guid.NewGuid();
        var hold = StockReservation.Hold(Guid.NewGuid(), order, Now.AddMinutes(35), Now);
        Assert.True(hold.IsActive);
        Assert.Equal(Now.AddMinutes(35), hold.ExpiresAt);

        hold.Expire(Now.AddMinutes(36));
        Assert.Equal(StockReservationStatus.Expired, hold.Status);
        Assert.Equal("expired", hold.EndReason);
        Assert.Throws<FulfillmentRuleException>(() => hold.Release("again", Now)); // ends once

        // A late payment re-opens the lapsed hold, without an expiry (a paid order's hold never lapses).
        hold.PinForPaidOrder(Now.AddMinutes(40));
        Assert.True(hold.IsActive);
        Assert.Null(hold.ExpiresAt);
        Assert.Null(hold.EndReason);

        hold.Confirm(Now.AddMinutes(41));
        Assert.Equal(StockReservationStatus.Confirmed, hold.Status);
        Assert.Throws<FulfillmentRuleException>(() => hold.PinForPaidOrder(Now)); // a sale is final
        Assert.Throws<FulfillmentRuleException>(() => hold.Expire(Now));
    }

    [Fact]
    public void A_release_before_its_reservation_leaves_a_released_tombstone()
    {
        var tombstone = StockReservation.Tombstone(Guid.NewGuid(), Guid.NewGuid(), "  checkout abandoned  ", Now);
        Assert.Equal(StockReservationStatus.Released, tombstone.Status);
        Assert.False(tombstone.IsActive);
        Assert.Null(tombstone.ExpiresAt);
        Assert.Equal("checkout abandoned", tombstone.EndReason);
        Assert.Throws<FulfillmentRuleException>(() => StockReservation.Hold(Guid.Empty, Guid.NewGuid(), null, Now));
    }
}
