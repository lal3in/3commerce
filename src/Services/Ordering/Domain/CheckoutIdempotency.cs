namespace ThreeCommerce.Ordering.Domain;

/// <summary>What a checkout retry with an already-used <c>Idempotency-Key</c> does (ADR-0074).</summary>
public enum CheckoutReattach
{
    /// <summary>The attempt still awaits payment: re-send its stored authorization (same order, same payment key, same intent).</summary>
    Authorize = 1,

    /// <summary>The order is placed: answer with the attempt's own result again, without asking Payments.</summary>
    Replay = 2,

    /// <summary>The attempt was cancelled (or is too old to re-authorize safely): the key is spent, start a new checkout.</summary>
    Closed = 3,
}

/// <summary>
/// Checkout's <c>Idempotency-Key</c> rules (ADR-0074, audit money F23 / messaging F14). The key belongs to the shopper's
/// cart; one key is one checkout. The first request persists the attempt (and starts its saga) BEFORE Payments is asked to
/// authorize, so every later request with the same key finds it and re-attaches — the same order id, the same payment
/// idempotency key, the same PSP intent — and is never a second charge.
/// </summary>
public static class CheckoutIdempotency
{
    /// <summary>The longest key accepted (the PSP's own key limit is 255; the payment key is the order id, not this).</summary>
    public const int MaxKeyLength = 200;

    /// <summary>The header a client sends the key in (the same one Payments' money endpoints read).</summary>
    public const string HeaderName = "Idempotency-Key";

    /// <summary>
    /// How long after the attempt a retry may still re-send its authorization. Payments re-creates the PSP intent under the
    /// SAME idempotency key, which the PSP only honours for a while (Stripe keeps keys 24 h); a re-send must stay well
    /// inside that, or the PSP would treat it as a new payment. The checkout saga cancels an unpaid attempt long before
    /// (its payment window, 30 min — ADR-0073), so in practice this only bounds a stuck attempt.
    /// </summary>
    public static readonly TimeSpan MaxReattachAge = TimeSpan.FromHours(12);

    /// <summary>
    /// The trimmed key, or null when none was sent. <paramref name="error"/> is set (and the key is null) when the value is
    /// present but unusable: longer than <see cref="MaxKeyLength"/>, or containing anything but printable ASCII.
    /// </summary>
    public static string? Normalize(string? raw, out string? error)
    {
        error = null;
        if (raw is null)
        {
            return null;
        }

        var key = raw.Trim();
        if (key.Length == 0)
        {
            return null;
        }

        if (key.Length > MaxKeyLength)
        {
            error = $"The Idempotency-Key header must be at most {MaxKeyLength} characters.";
            return null;
        }

        if (key.Any(c => c is < '!' or > '~'))
        {
            error = "The Idempotency-Key header may contain only printable ASCII characters.";
            return null;
        }

        return key;
    }

    /// <summary>What a retry with this attempt's key does at <paramref name="now"/>.</summary>
    public static CheckoutReattach Decide(CheckoutAttempt attempt, DateTimeOffset now) => attempt.Status switch
    {
        CheckoutAttemptStatus.Confirmed => CheckoutReattach.Replay,
        CheckoutAttemptStatus.AwaitingPayment when now - attempt.CreatedAt <= MaxReattachAge => CheckoutReattach.Authorize,
        _ => CheckoutReattach.Closed,
    };
}
