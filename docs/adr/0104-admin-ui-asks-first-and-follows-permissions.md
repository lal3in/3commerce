# ADR-0104: Admin UI asks before destructive actions and follows the operator's permissions

- Status: Accepted (audit E13, 2026-12)

## Context
Several admin buttons ran a destructive call on the first click (product delete, Xero mapping delete, subscription cancel, archives, disable, payout reject), unlike Orders/Reviews/Rbac which already asked. And every page is gated by the coarse `Roles="admin"` while services decide per permission (ADR-0025), so operators with custom roles saw buttons that answered 403.

## Decision
- `Components/Shared/ConfirmButton.razor`: one two-click button (first click arms and the label becomes "Confirm?"; focus loss disarms). Applied to Catalog Delete, XeroMappings Delete, Subscriptions Cancel, Carriers Disable, CommerceOps Archive, Currencies Disable, Entities/Suppliers Archive, PaymentAccounts Archive, SupplierPayouts Reject/Archive/Deactivate instruction. Security's secret deactivation already asked (ADR-0092). Reject flows that require a typed reason keep that as their deliberate step.
- `AdminPermissions` (loaded once per circuit from Identity `/me/permissions`, fail-closed) gains `RbacView`/`RbacManage`; `RequirePermission` hides nav entries; Rbac disables role mutations without `rbac.role.manage`; the Rbac nav entry needs `rbac.role.view`. Refund / subscription buttons were already gated (E3, refund enforcement). Pages whose server enforcement is still role-based were not gated, so the UI never hides what the service would allow.
- The services stay authoritative; the UI is advisory.
- i18n: a unit test fails when a new admin key is missing from any locale; the 177 keys that predate it fall back to English and are pinned in `ResxKnownUntranslated.txt` (shrink-only).

## Consequences
SupplierPortal pages stay `[Authorize]` and scoped by the supplier-entity claim server-side; not changed.
