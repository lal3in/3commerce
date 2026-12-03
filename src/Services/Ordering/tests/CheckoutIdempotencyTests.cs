using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Tests;

/// <summary>
/// Checkout's Idempotency-Key rules (ADR-0074, audit money F23 / messaging F14): which keys are accepted, and what a
/// retry with an already-used key does — re-authorize the recorded attempt, replay a placed order, or refuse a closed one.
/// The HTTP behaviour (one Payment per key, concurrent submits, timeout re-attach) is pinned in CheckoutIdempotencyTests
/// of the integration suite.
/// </summary>
public class CheckoutIdempotencyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("b0f6c4a2-6a51-4c39-9f0e-1f4c1d1f3a77", "b0f6c4a2-6a51-4c39-9f0e-1f4c1d1f3a77")]
    [InlineData("  key-1:attempt-2  ", "key-1:attempt-2")]
    public void A_missing_or_well_formed_key_is_accepted(string? raw, string? expected)
    {
        Assert.Equal(expected, CheckoutIdempotency.Normalize(raw, out var error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("café")]
    [InlineData("tab\tinside")]
    public void A_key_with_anything_but_printable_ascii_is_refused(string raw)
    {
        Assert.Null(CheckoutIdempotency.Normalize(raw, out var error));
        Assert.Contains("printable ASCII", error);
    }

    [Fact]
    public void A_key_longer_than_the_limit_is_refused()
    {
        Assert.Equal("k", CheckoutIdempotency.Normalize("k", out _));
        Assert.NotNull(CheckoutIdempotency.Normalize(new string('k', CheckoutIdempotency.MaxKeyLength), out var ok));
        Assert.Null(ok);

        Assert.Null(CheckoutIdempotency.Normalize(new string('k', CheckoutIdempotency.MaxKeyLength + 1), out var error));
        Assert.Contains("at most 200", error);
    }

    [Fact]
    public void A_placed_order_is_replayed_however_old()
    {
        var attempt = Attempt(CheckoutAttemptStatus.Confirmed, createdAt: Now.AddDays(-3));
        Assert.Equal(CheckoutReattach.Replay, CheckoutIdempotency.Decide(attempt, Now));
    }

    [Fact]
    public void An_attempt_awaiting_payment_is_re_authorized_within_the_reattach_age()
    {
        Assert.Equal(CheckoutReattach.Authorize, CheckoutIdempotency.Decide(Attempt(CheckoutAttemptStatus.AwaitingPayment, Now), Now));
        Assert.Equal(
            CheckoutReattach.Authorize,
            CheckoutIdempotency.Decide(Attempt(CheckoutAttemptStatus.AwaitingPayment, Now - CheckoutIdempotency.MaxReattachAge), Now));
    }

    [Fact]
    public void An_attempt_older_than_the_psp_key_window_is_never_re_authorized()
    {
        // The PSP forgets idempotency keys (Stripe: 24 h); re-sending after that would create a NEW intent — a second charge.
        Assert.True(CheckoutIdempotency.MaxReattachAge < TimeSpan.FromHours(24));
        var stale = Attempt(CheckoutAttemptStatus.AwaitingPayment, Now - CheckoutIdempotency.MaxReattachAge - TimeSpan.FromSeconds(1));
        Assert.Equal(CheckoutReattach.Closed, CheckoutIdempotency.Decide(stale, Now));
    }

    [Fact]
    public void A_cancelled_attempt_is_closed()
    {
        Assert.Equal(CheckoutReattach.Closed, CheckoutIdempotency.Decide(Attempt(CheckoutAttemptStatus.Cancelled, Now), Now));
    }

    private static CheckoutAttempt Attempt(CheckoutAttemptStatus status, DateTimeOffset createdAt) => new()
    {
        Id = Guid.CreateVersion7(),
        Email = "buyer@example.test",
        Currency = "EUR",
        Status = status,
        ShipName = "B",
        ShipLine1 = "1 St",
        ShipCity = "Berlin",
        ShipPostcode = "10115",
        ShipCountry = "DE",
        IdempotencyKey = "key",
        CreatedAt = createdAt,
    };
}
