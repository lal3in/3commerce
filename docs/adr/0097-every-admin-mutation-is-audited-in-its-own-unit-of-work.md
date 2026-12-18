# 0097 — Every admin mutation is audited in its own unit of work

Status: Accepted — implemented
Area: Admin / Audit / Fulfillment / Pricing / Payments / Identity / Catalog / Marketing / Usage / Entity
Decided: audit 2026-12-03 remediation, work package E5 (audit money F19, security F-P, messaging F4)
Touches: [0091](./0091-payments-admin-bound-to-the-callers-tenant.md) (`AdminTenant`), [0093](./0093-admin-surfaces-bound-to-the-acting-tenant.md) (admin tenant binding)

## Context

AGENTS.md: every admin mutation records an audit entry AND publishes `AuditEntryRecorded` in the SAME unit of work. The audit
found a long tail that did neither: Fulfillment had no audit recorder at all (inventory, holds, shipments, carriers,
dropship availability); Pricing price create; Payments billing schedule and the operator's Xero sync; Identity RBAC
set-permissions / assign / remove / delete and the tenant MFA policy; Catalog review delete, product assignment to a
storefront, the product-type shipping policy and the supplier import; Marketing campaigns, content and short links;
Usage provision / record / bill-overage; Entity supplier-onboarding start, duplicate scan / override and customer links.
Re-verified on develop `f8312590`: WebhookSecretAdminEndpoints (D2), CreateRole, AdminUsers (service-level) and the B5/B6/D1-D3/E3
audits were already in place and are untouched.

## Decision

1. Each service that lacked one registers the publish-only recorder (`AddAuditRecorder("fulfillment" | "pricing" | "marketing" |
   "usage")`; the others already had it) and every admin mutation calls
   `audit.RecordAsync(user.Mutation(tenantId, "Resource", id, "service.resource.action", summary), ct)` BEFORE the one
   `SaveChanges` that commits the change. The entry is therefore published through the bus outbox in that same transaction:
   all or nothing, and a refused change (400/404/409, a rule exception thrown before the save) records nothing.
2. Where the change is committed inside a service method (inventory, holds, carriers, packages, RBAC, usage, content,
   product-type policy, Entity links, ...), the method takes an optional `staged` callback that the endpoint fills with the
   audit call; it runs after the change is staged and just before `SaveChanges`. Internal callers (consumers, jobs,
   the auto-hold) pass nothing and record nothing, so the audit trail stays "admin mutations only". Rejected: auditing after
   the service returns (a second commit; the exact bug E3 fixed for renewals) and injecting the recorder into every service.
3. The entry carries the acting tenant (the row's own tenant, which `AdminTenant` already tied to the caller), the actor from the
   internal claims, a namespaced action and a one-line summary with before/after where cheap (stock `0 -> 12`, the role's
   permission keys, the MFA policy, the billing time). **No secrets**: carrier credential references, webhook secrets, content
   payloads and review text are never copied - the summary says only that a credential reference was replaced.
4. Two operator triggers whose work commits in its own scope (the supplier import, the Xero daily sync) are audited right after
   the run, in the request's own scope, and only when the run actually happened (an already-posted Xero day is a no-op).
5. A guard test (`AdminMutationAuditGuardTests`, unit lane) scans the endpoint sources and fails when an admin-group
   POST/PUT/PATCH/DELETE handler does not reference the recorder. Deliberate exceptions are listed in the test with a reason:
   the catalog image upload (object store only), the supplier change-request routes (audited inside
   `SupplierChangeRequestService`), the Development-only `/dev/admins` bootstrap, and the signed preview-link mint.

## Consequences

- No wire change: no endpoint, DTO or enum changed (`docs/api` untouched). New audit actions appear in the Audit timeline.
- Known limits, not fixed here: the billing-schedule and Xero routes are not bound to a tenant (the schedule is per storefront
  with no tenant column), so their entries are filed under the operator's own tenant; Entity's older supplier transitions still
  audit in a second save (`RecordSupplierAuditAsync`) - only the routes that had no audit were moved to the same-save form.
