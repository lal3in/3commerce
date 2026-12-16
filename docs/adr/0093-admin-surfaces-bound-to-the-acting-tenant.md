# ADR-0093: Admin surfaces are bound to the acting tenant; platform staff is an explicit flag

Status: Accepted — implemented (audit D3, security F-A + the two D1 carry-overs)
Extends: [0023](./0023-strict-multi-tenancy.md) (strict multi-tenancy), [0024](./0024-tenant-isolation-postgres-rls.md) (RLS),
[0025](./0025-pdp-pep-dynamic-rbac.md) (PDP/PEP + RBAC), [0085](./0085-step-up-mfa-enforced.md) (step-up),
[0091](./0091-payments-admin-bound-to-the-callers-tenant.md) (the `AdminTenant` rule, Payments),
[0092](./0092-webhook-secrets-platform-only-and-account-bound.md) (platform-only permissions)

## Context

ADR-0091 bound Payments' admin surface to the caller's tenant. The other services were still tenant-blind:

- **Ordering.** `/admin/orders` listed, showed and cancelled every tenant's orders. `/admin/promotion-redemptions` trusted
  `?tenantId=`.
- **Catalog.** Products, settings, offers, promotions, product-type policy and storefronts took the tenant from the
  body or query (or fell back to `Tenancy:DefaultTenantId`). Rows loaded by id (product, storefront, offer, promotion,
  publication, review) had no tenant check.
- **Identity RBAC.** The RBAC endpoints trusted `?tenantId=` / body `tenantId` and loaded roles and memberships by id
  with no tenant check. `AssignRole` never compared the role's tenant with the membership's. `SetRolePermissions`
  edited built-in roles, which the bootstrapper silently re-templates at the next login. The only gate was the coarse
  `admin` role claim.
- **The other services.** Fulfillment, Marketing, Pricing, Usage, Entitlement, Audit and Entity currencies all used the
  `tenantId ?? DefaultTenantId(config)` pattern on their admin groups.
- **Platform staff was implicit.** `IdentityBootstrapper` made every `admin`-role user's principal `IsPlatformAdmin` at
  first login, so every admin was a platform admin. The gateway minted only `role=admin`. `CanActForTenant` required the
  `master` role, which nobody held, so no platform admin could act for another tenant (ADR-0091 left this to D3).
- **Support.** RMA refunds carried no tenant (`RefundRequested.TenantId` stayed null; ADR-0091 § 3), because Support's
  order snapshot had none. The admin RMA queue served every tenant's RMAs.

## Decision

### 1. Platform staff is an explicit principal flag, carried as a claim

- `Principal.IsPlatformAdmin` is the only source. Identity's introspection reports it (`SessionInfo.IsPlatformAdmin`,
  appended). The gateway mints `platform_admin: "true"` for such a session only. The role claim stays `admin`, so every
  role-based policy (`AdminPolicy`, `CanActForSupplier`, the Admin UI) is unchanged.
- `InternalClaimsAuth.IsPlatformStaff` is the `platform_admin` claim or the `master` role (service tokens).
  `CanActForTenant` and `PermissionGate`'s platform-only check use it.
- **Never derived from the role.** `EnsureHumanPrincipalForUserAsync` (a user's first login) no longer makes an admin a
  platform admin. The one exception is bootstrap: while no active human platform admin exists, the first admin to sign
  in becomes one, so the platform always has an operator who can act across tenants (the ADR-0023 "≥ 1 MasterGlobal"
  invariant).
- **Dev seed.** The dev seed admin (`DevAdminSeeder`) stays a platform admin, so the Admin console and the e2e suites
  work as before. `POST /dev/admins` (Development only) takes `platformAdmin: false` to create a tenant admin, and
  `tenantId` to create it in another existing tenant (platform staff only). That is the path to a non-platform tenant
  admin for live checks. `PdpTestSupport.SeedStaffUserAsync(…, tenantId)` is the integration-test fixture (from D1).
- A gateway cache entry from before the flag existed reads `false` for at most its 60 s TTL. An Identity that does not
  report the flag mints no claim.

### 2. Every admin surface binds the acting tenant (`AdminTenant`, ADR-0091 § 2)

The acting tenant is the caller's `tenant` claim. A named `tenantId` is honoured only under `CanActForTenant`, else
`403 tenant_forbidden`. A row of another tenant loaded by id is `404`.

- **Ordering.** The order list is filtered by the acting tenant (`?tenantId=` honoured for platform staff). Detail and
  cancel check the order's tenant (404). Coupon usage resolves its tenant.
- **Catalog.**
  - Products: list, get, create, update and delete. An update moving a product to another tenant needs that tenant
    too.
  - Settings, republish-facts, offers, promotions, product-type policy, reviews (a review is its product's), and every
    storefront action: list, create, duplicate, update, domains, readiness, preview link, transitions, product
    assignment and publication, and the product-to-storefronts view.
  - Import runs write into the host default tenant and carry no tenant of their own, so only a caller who may act for
    that tenant sees or triggers them.
- **Identity RBAC.** Roles are listed and created in the resolved tenant. Set-permissions, delete, assign and remove load
  the role and the membership and answer 404 for another tenant's. A tenant-less template role is never owned.
  - **PEP.** Each endpoint asks the PDP (in-process `PolicyDecisionService`) for `rbac.role.view` or `rbac.role.manage`
    in the caller's own tenant. A denial is `403 permission_denied`, Denied-audited, the same shape as `PermissionGate`.
  - **Assignment.** `RbacManagementService.AssignRoleAsync` refuses a role whose tenant is not the membership's:
    `409 role_tenant_mismatch`, even for platform staff.
  - **Built-in roles.** `SetRolePermissionsAsync` refuses a built-in or system role: `409 role_locked` ("duplicate the
    role to customise it"). Its template is code-defined and re-applied at every login (ADR-0025, 2026-11-05), so an
    edit never stuck. The Admin RBAC page disables Edit for built-in roles.
- **The other admin groups (declarative).** `AdminTenant.BindAdminTenant()` is an endpoint-filter factory on the admin
  route groups of Fulfillment (inventory, shipments, packages, dropship, carriers, holds), Marketing (short links,
  content, campaigns, analytics), Pricing, Usage, Entitlement, Audit and Entity (entities, seller identity, currencies).
  - It finds the handler's `tenantId` parameter and any request-body `TenantId` property.
  - A named tenant the caller cannot act for is `403` before the handler runs.
  - A missing one is set to the caller's own tenant, so a `?? DefaultTenantId(config)` fallback can no longer reach
    another tenant.
  - Handlers that load by id with no tenant in the service call check `Owns` explicitly: shipment list and tracking,
    campaign transitions, price quote. Entity is additionally RLS-scoped to the claim tenant by `UseTenantScope`.
  - The explicit `Resolve` in Ordering, Catalog and Identity is kept because it reads better where the tenant feeds
    queries directly. The filter is for the services whose handlers pass the tenant into a tenant-keyed service call.

### 3. Support order snapshots carry their tenant; RMA refunds name it

- `OrderSnapshot.TenantId` (nullable, migration `SnapshotOrderTenant`) is projected from `OrderConfirmed.TenantId`
  (ADR-0028). A re-delivered event fills a missing one, like the owner. `RequestRmaRefundActivity` sets
  `RefundRequested.TenantId` from it, so Payments refunds only a payment of that tenant (ADR-0091 § 3, completed).
- **Backfill.** `order-confirmed-backfill support-order-owner` now also selects tenantless snapshots (sent even for a
  guest order, message id `v2` so earlier owner fills are not inbox-dropped). Until filled:
  - a snapshot counts as the host default tenant's (the single-tenant era's tenant);
  - its refund carries no tenant, so Payments matches by order as before.
  - A guessed tenant in a migration was rejected: a wrong guess would make Payments refuse a legitimate refund.
- **Admin RMA endpoints.** The list is filtered by the snapshot tenant; legacy null snapshots are listed for the host
  default tenant. Approve, deny, return-received and disposition answer 404 for another tenant's RMA, as does an admin
  refund of another tenant's order. Audit entries and `RestockRequested` use the RMA's tenant, not
  `Tenancy:DefaultTenantId` and not a request-named tenant.

## Not changed (listed for follow-up)

- **Ordering `/admin/checkouts`.** Saga-state counts; `CheckoutState` has no tenant, so this aggregate stays
  platform-wide.
- **Support tickets.** `Ticket` has no tenant. Binding the admin ticket queue needs a `TenantId` from the creating
  customer's claim, plus a backfill.
- **Workflow job runs.** `/admin/workflow/*` lists platform jobs, which have no tenant.
- **PEP beyond Identity RBAC.** Ordering's `order.view`/`order.manage` and Catalog's `catalog.product.*` /
  `tenant.manage` are still gated by the `admin` role plus the tenant binding. Adding PEPs there means `PermissionGate`
  (PDP over HTTP) in those services and seeded staff in their fixtures.
- **RLS scope for platform staff acting for another tenant in Entity.** `UseTenantScope` scopes Entity's DB transaction
  to the caller's own claim tenant, so a platform admin naming another tenant reads nothing there (fails closed,
  pre-existing).
- RBAC change audits (security F-P) are audit E5's.

## Rejected

- **Mint `role=master` for platform admins.** Every `IsInRole("admin")` check (policies, supplier guard, audit actor
  role, the Admin UI) would have to learn `master`. A separate flag keeps the role semantics and is additive.
- **Keep `IsPlatformAdmin = Role == admin`.** That is the bug: the first per-tenant admin would be platform staff.
- **Per-handler edits in every service.** The declarative binding covers the `tenantId ?? DefaultTenantId` pattern
  uniformly and protects new endpoints added to those groups. Explicit handler code is still required for by-id rows.

## Consequences

- With one tenant (dev, today's deployments), nothing changes for the seed admin: it is platform staff and its own
  tenant is the default one the Admin console sends.
- Integration fixtures mint `platform_admin` via `MintInternalClaims(…, platformAdmin: true)` (Phase3/Phase4). The RBAC
  step-up tests use real PDP-backed operators.
- Pinned by:
  - `AdminTenantScopingTests` (Phase4);
  - `OrderingAdminTenantScopingTests` (Phase3);
  - `RbacManagementServiceTests` (built-in lock, cross-tenant assignment);
  - `SupplierClaimAuthTests` (`CanActForTenant` / `IsPlatformStaff`);
  - `StepUpClaimsTests` (gateway minting);
  - `RmaRefundAttributionTests` / `RmaRefundTaxTests` (RMA tenant);
  - `SupportOrderOwnerBackfillTests` (tenantless backfill).
