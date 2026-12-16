# ADR-0091: Payments data and its admin surfaces are bound to the caller's tenant

Status: Accepted — implemented (audit D1, money F4 + the tenant part of F13)
Extends: [0023](./0023-strict-multi-tenancy.md) (strict multi-tenancy), [0024](./0024-tenant-isolation-postgres-rls.md) (RLS),
[0025](./0025-pdp-pep-dynamic-rbac.md) (PDP/PEP), [0076](./0076-payments-for-cancelled-orders-are-refunded.md) (orphan refunds),
[0085](./0085-step-up-mfa-enforced.md) (step-up on money surfaces)

## Context

Payments' admin surface was tenant-blind. Today every admin is a platform admin (`IdentityBootstrapper` makes the
bootstrap admin's principal `IsPlatformAdmin`), so nothing leaked yet, but the first per-tenant admin would have been
able to:

- refund another tenant's customer: `POST /admin/refunds` only asked the PDP for `payment.refund` in the caller's
  own tenant, and `ExecuteRefundConsumer` found the payment by order id or charge reference alone. `payments."Payments"`
  had no tenant column, and the refund's audit entry was recorded under `Tenancy:DefaultTenantId`;
- read every tenant's books: `GET /admin/ledger/entries|balances|accounts` returned the whole ledger;
- manage another tenant's payment accounts (`?tenantId=` on the list, a body `tenantId` on create, no check on the
  by-id actions), supplier payout bank accounts and instructions (the same pattern), and subscriptions
  (`?tenantId=` on list, detail, renew and cancel).

Also, the operator who created or re-keyed a supplier payout bank account could approve it. One person could point
supplier money at an account and "verify" it.

## Decision

1. **A payment carries its tenant.** `Payment.TenantId` (NOT NULL) is set:
   - from `AuthorizePayment.TenantId` for a checkout payment, through `CheckoutSettlement.TenantOf`. A message from an
     older Ordering falls back to the host default, as the vault read already did;
   - from the subscription for a renewal payment;
   - from the usage charge for a usage-charge payment.

   `Refund.TenantId` is its payment's tenant. `StorefrontLedgerAccounts.TenantId` (nullable) is projected from
   `StorefrontConfigChanged.TenantId`.
2. **The acting tenant comes from the caller's claims.** `AdminTenant` (BuildingBlocks `Auth`) resolves it:
   - the gateway-minted `tenant` claim is the default;
   - a request may still name a tenant (the Admin console's tenant field, `?tenantId=` / body `tenantId`), but that
     tenant is honoured only when `InternalClaimsAuth.CanActForTenant` allows it: the caller's own tenant, or any
     tenant for platform staff (the `master` role);
   - otherwise the answer is `403` problem+json with `errorCode: tenant_forbidden`, and a missing claim fails closed
     the same way;
   - a row loaded by id whose tenant the caller cannot act for is a `404` (not yours), never a `403`. This applies to
     payment accounts (update, make-default, readiness, submit, activate, suspend, archive), payout bank accounts
     (update, approve, reject, archive), payout instructions and subscriptions.

   Creates use the resolved tenant (an empty body `tenantId` is the caller's own).
3. **Refunds.**
   - `POST /admin/refunds` first resolves the payment (by order or charge reference). If there is none, or its tenant
     is not one the caller can act for, the answer is `404`, logged as a security warning. This check runs after the
     permission and step-up gates and before the idempotency guard.
   - `RefundRequested` gains an appended `TenantId`. The endpoint and the orphan refund set it, and
     `ExecuteRefundConsumer` then refunds only a payment of that tenant. Support's RMA path leaves it null, because its
     order snapshot has no tenant; matching there stays by order.
   - The refund audit entry is recorded under the payment's tenant, not `Tenancy:DefaultTenantId`.
4. **Orphan refunds (amends ADR-0076 § 3).** `CancelledOrderPayments` records its `payments.payment.orphan_refund`
   audit entry and requests the refund under the payment's tenant. The refund row gets that tenant too.
5. **Ledger reads by tenant.** Journal entries carry no tenant. A posting belongs to a storefront through the
   `store-{id:N}` token in its account codes, the same attribution the existing storefront filter uses. A storefront
   belongs to the tenant Payments knows from `StorefrontLedgerAccounts.TenantId` or from a `PaymentAccount` of the
   store (`LedgerTenantView`).
   - Any tenant except the host default sees only entries that touch one of its stores, the balances of its stores'
     accounts, and its stores' charts. A tenant with no store sees nothing.
   - The host default tenant (the platform's own tenant from the single-tenant era) sees everything except other
     tenants' stores. It owns the shared pre-storefront accounts (`revenue.sales`, `cash.stripe`) and any store whose
     tenant has not been learned yet. With one tenant, the reads are unchanged.
   - The filter is a `LIKE ANY` over the store patterns.
6. **Four-eyes on payout bank-account approval.**
   - `SupplierBankAccount.CreatedBy` and `LastEditedBy` record the internal-claims `sub` on create and on every edit.
   - `Approve(approver, …)` refuses the creator and the last editor (`FourEyesViolationException`). The endpoint answers
     `403 four_eyes_required` and records a `Denied` audit entry.
   - Rows from before this change have no creator or editor recorded, so only an editor recorded from now on is
     refused.
7. **Backfill** (migration `PaymentTenantBinding`, `BackfillSql`). Each payment gets the most specific tenant the data
   proves:
   - its subscription's (renewal);
   - its usage charge's (by reference);
   - its subscription order's (order payment);
   - its storefront's payment account's;
   - else the seeded default tenant `…0001`, because a migration cannot read `Tenancy:DefaultTenantId`.

   Refunds take their payment's tenant (by intent, else the order's checkout payment), else the seeded default.
   Storefront projections take their payment account's tenant, else stay NULL until the next `StorefrontConfigChanged`.
   The zero default used to add the NOT NULL columns is dropped afterwards.
8. **Row-level security on Payments, Refunds and the journal: not now.** Application-level filters (above) instead.
   - The webhook processor finds payments by provider intent id with no tenant in hand: a global, secret-keyed lookup,
     like session introspection.
   - Journal entries have no tenant column and are append-only behind triggers, so a backfill UPDATE is refused by
     design.
   - Most writers are cross-tenant background consumers (COGS, carrier labels, returned goods, Xero sync, renewals,
     usage billing).

   FORCE RLS would have to run nearly every path in platform scope, which buys no isolation. Revisit this when journal
   entries carry a tenant: an additive column written by every posting site, backfilled through a sanctioned trigger
   bypass. The vault tables (`PaymentCustomers`, `SavedPaymentMethods`) stay under FORCE RLS.

## Rejected

- **Trust `?tenantId=` and check only the role.** That is the bug.
- **Drop the tenant parameters.** The Admin console's tenant field and the CLI name a tenant, and platform staff
  legitimately act for one, so the parameter stays and is authorized with `CanActForTenant`.
- **A `403` for another tenant's row by id.** It confirms that the id exists. `404` matches the customer-ownership
  rule in `docs/reference/api.md`.
- **Platform-only ledger reads.** Tenant operators need their own books. The storefront attribution gives them those
  without a journal schema change.

## Consequences

- Platform admins keep working unchanged in their own (default) tenant, which is the tenant the Admin console sends.
  Acting for another tenant needs the `master` role claim. The gateway does not mint `master` from
  `Principal.IsPlatformAdmin` yet; that is audit D3's territory (Identity RBAC/tenant scoping).
- Integration fixtures now seed real payments before refunding, and mint operators of the test's own tenant.
- Pinned by:
  - `PaymentsTenantBindingTests` (a tenant-B non-platform admin gets 404/403 across refunds, ledger, accounts, payouts
    and subscriptions; tenant-A's admin and master staff acting for A succeed, refunded and audited under A; four-eyes
    end to end);
  - `PaymentTenantBackfillTests` (migrates a scratch DB across the backfill);
  - unit tests (`SupplierPayableTests` four-eyes, `RefundReversalSplitTests` tenant-bound consumer,
    `OrphanPaymentRefundTests` tenant on the orphan refund and audit).
