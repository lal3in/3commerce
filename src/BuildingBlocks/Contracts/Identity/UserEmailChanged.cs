namespace ThreeCommerce.BuildingBlocks.Contracts.Identity;

/// <summary>
/// Published when an operator changes a user's email address and the OLD address had been verified (audit F-Q, ADR-0099).
/// Records other services keep keyed by customer email (subscriptions, usage charges, usage balances, entitlements, the
/// payment vault) belong to the person, not to the address, so each re-keys them from <paramref name="OldEmail"/> to
/// <paramref name="NewEmail"/> (both normalized lower-case) — otherwise whoever next registers the freed old address
/// would find them. Never published for an old address that was never verified: those rows were not provably this user's.
/// </summary>
public record UserEmailChanged(Guid TenantId, Guid UserId, string OldEmail, string NewEmail);
