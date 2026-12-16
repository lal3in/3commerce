namespace ThreeCommerce.BuildingBlocks.Contracts.Payments;

/// <summary>
/// The money for a recurring purchase went back to the customer, so the access it bought ends (audit E3 / money F21,
/// decision D2, ADR-0096). Payments publishes it when an order with recurring lines is FULLY refunded or loses a
/// chargeback (<see cref="Lines"/> null: every entitlement of the order), or when a renewal's own charge is (the
/// subscription's product line only). Payments has already cancelled the subscription(s) — no further renewals; the
/// Entitlement service cancels the matching access. A partial refund publishes nothing. Idempotent for the consumer:
/// a redelivery (or a refund and a chargeback of the same order) cancels nothing more.
/// </summary>
/// <param name="Reason"><c>refunded</c> or <c>charged_back</c>.</param>
public record EntitlementsRevoked(
    Guid TenantId,
    Guid OrderId,
    IReadOnlyList<RevokedEntitlementLine>? Lines,
    string Reason,
    DateTimeOffset RevokedAt);

/// <summary>One product line of an order whose access is revoked.</summary>
public record RevokedEntitlementLine(Guid ProductId, Guid? VariantId);
