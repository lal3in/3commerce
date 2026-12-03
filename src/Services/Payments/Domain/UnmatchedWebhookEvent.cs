namespace ThreeCommerce.Payments.Domain;

/// <summary>
/// A provider webhook event whose payment intent is not (yet) known here (ADR-0075). It is NOT recorded in the
/// <see cref="WebhookInboxEntry"/> inbox — the endpoint answers 409 so the provider redelivers it — until either its
/// payment appears (the row is deleted and the event processed) or the retry window since <see cref="FirstSeenAt"/>
/// runs out (the event is then accepted unmatched, inbox-recorded and alerted on). Rows the provider stopped
/// redelivering are purged once unseen for the window, so the table holds only the current backlog.
/// </summary>
public class UnmatchedWebhookEvent
{
    public required string EventId { get; init; }
    public required string PaymentIntentId { get; init; }
    public PaymentWebhookKind Kind { get; init; }
    public DateTimeOffset FirstSeenAt { get; init; }
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>Deliveries seen so far, the first included.</summary>
    public int Attempts { get; set; }
}
