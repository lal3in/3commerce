# ADR-0092: Webhook secrets are platform-only and bound to the payment account they sign for

Status: Accepted — implemented (audit D2, money F18)
Extends: [0025](./0025-pdp-pep-dynamic-rbac.md) (PDP/PEP), [0039](./0039-payment-provider-architecture.md) (provider
registry and accounts), [0075](./0075-early-webhooks-are-retried-not-lost.md) (unmatched / deferred webhooks),
[0085](./0085-step-up-mfa-enforced.md) (step-up), [0091](./0091-payments-admin-bound-to-the-callers-tenant.md) (tenant binding)

## Context

`/webhooks/{provider}` is public; the signature is the only trust boundary. Before this change:

- `/admin/webhook-secrets` was gated by `AdminPolicy` alone, the tenant `admin` role claim. It had no PDP permission and
  no audit entry (the step-up of ADR-0085 was the only extra gate).
- Secrets had no owner. `WebhookSecretService.GetActiveSecretsAsync` returned every active secret of the provider, and
  `StripePaymentProvider.ParseWebhook` (like the skeleton providers) accepted a signature from any of them.

So any tenant admin could register a secret of their own and sign a `payment_intent.succeeded` for any tenant's intent.
`PaymentEventProcessor` would book a sale and publish `PaymentSucceeded`, and the order would be confirmed and fulfilled
unpaid. The same secret could forge dispute events that reverse revenue, and `deactivate` could switch off the real
secret so genuine webhooks stopped. The hole is latent while every admin is platform staff, and Critical once per-tenant
admins exist.

## Decision

### 1. Only platform staff manage webhook secrets

- A new permission `payment.webhook_secret.manage` (High risk) is marked **platform-only** in `PermissionRegistry`
  (`PermissionDef.PlatformOnly`). No default role carries it: the tenant `admin` template is `TenantPermissionKeys`,
  which excludes platform-only keys. `RbacRules.EnsureKnownPermissions` refuses it in any role, so neither role create
  nor set-permissions can grant it. The RBAC permission list (`GET /admin/rbac/permissions`) does not offer it.
  - A MasterGlobal principal (`Principal.IsPlatformAdmin`) is granted it like every permission.
- `PermissionGate` gains `platformOnly`. With it, the PDP must allow the permission **and** the caller must be platform
  staff: the PDP's `IsPlatformAdmin`, or the gateway-minted `master` role claim.
  - The gateway still mints `admin` for platform admins (ADR-0091 leaves minting `master` to D3), so the PDP's
    `IsPlatformAdmin` is what makes the gate usable today.
- The whole `/admin/webhook-secrets` group, list included, runs that gate as a **group endpoint filter**. A group filter
  runs before the endpoints' own filters, so a tenant admin is refused before any step-up prompt.
  - The refusal is `403` problem+json `errorCode: permission_denied`, with `permission` and `platformOnly: true`.
  - A `Denied` audit entry `payments.webhook_secret.manage` is recorded.
- The step-up stays on register and deactivate (ADR-0085).
- **Audit in the same unit of work** (the service methods only stage their writes):
  - `payments.webhook_secret.register` and `.deactivate` from the endpoints. An account secret is audited under its
    account's tenant; a platform secret under the operator's tenant.
  - `payments.webhook_secret.rotate` when activating a payment account registers its endpoint and rotates in its secret.
  - `payments.webhook_secret.deactivate` when suspending an account retires its secrets.
  - These entries are written with the account transition. `SyncOnActivateAsync` used to commit the secret on its own,
    before the transition's audit entry; it now only stages it.
- Admin `Security.razor` shows the webhook-secret section only to platform staff holding the permission
  (`AdminPermissions.HasPlatformAsync`, from `GET /me/permissions`'s `isPlatformAdmin`). Deactivating takes two clicks:
  the first arms the button, which then reads **Confirm deactivate**, with Cancel. The page shows each secret's account
  ("platform" when it has none) and takes an optional payment-account id on register.

### 2. A secret belongs to an account; a payment records its account

- `WebhookSecret.PaymentAccountId` (nullable, FK to `PaymentAccounts`, Restrict). Null means a **platform secret**: the
  platform's own endpoint, which serves the synthetic host-default account (`PaymentAccountId = Guid.Empty`).
  - `WebhookRegistrationService` binds the secret it gets from the provider on activation to that account.
  - The admin `POST` takes an optional `paymentAccountId`. It must be an existing account of the same provider, else
    `400`.
- `Payment.PaymentAccountId` (nullable) records the configured account that settled the payment.
  - `AuthorizePaymentConsumer` sets it when the `Payment` is created, and `RecordIntentAsync` keeps it in step when a
    retry settles elsewhere.
  - It is null when the payment settled through the host default account: renewals and usage charges (always on the
    default), and storefronts without a configured account.
- **Verification.** The endpoint tries each active candidate on its own: the provider's registry secrets, newest first,
  plus the `Stripe:WebhookSecret` config value as a platform secret while no active platform registry secret exists.
  The endpoint collects every candidate that verifies (Stripe signs with two secrets during its own roll) into a
  `WebhookSignature`.
- **The binding check runs in `PaymentEventProcessor`.** It runs once the event's payment or charge attempt is
  resolved (including the ADR-0075 `metadata.order_id` attach), and before anything is written. A signature may change:
  - **a payment of account A**: when one of A's secrets signed it. A platform secret counts only while A has no active
    secret of its own for the provider, for example a provider without endpoint management or an account whose endpoint
    was disabled. Another account's secret never counts, even within the same tenant.
  - **a payment with no account** (platform-settled, or from before this column): when a platform secret signed it, or
    a secret of an account of the payment's tenant. Legacy payments are not backfilled: the data cannot prove which
    account settled them, and the tenant bound keeps the cross-tenant property.
  - **a renewal or usage charge attempt**: same as a payment with no account, against the attempt's tenant.
  - **an unknown intent**: any verifying secret. Such an event is only parked and answered `409` for redelivery
    (ADR-0075), or accepted unmatched after the window; it books nothing. Each redelivery is checked against the owner
    that is known by then.
  - **an internal event** (the Development-only simulate hooks): `WebhookSignature.Internal`.
- **A refused event** is not applied and not recorded. The tracker is cleared, so an attached intent id is dropped too.
  - The outcome is `WebhookOutcome.SignerRefused`, answered **`202 Accepted`**. Security log `WebhookSignerRefused`
    (event id 4206) records the event, owner and signer ids, never a secret. The metric is
    `payments_webhook_signer_refused_total{kind}`.
  - Why a 2xx: every PaymentAccount's endpoint is registered against the platform's provider credentials (ADR-0039
    resolves credentials per provider, not per account). Each of those endpoints therefore receives every event, signed
    with its own secret. The owning account's delivery applies the event; a 4xx on the others would only make the
    provider retry them for days.
- **Suspending an account deactivates its secrets** with its endpoint. Otherwise its still-active secrets would keep a
  platform secret from verifying its payments, and a later dispute could find no secret allowed to apply it. Rotation
  keeps working: an account may hold several active secrets, and every one applies its payments until it is
  deactivated.
- **Migration `WebhookSecretAccountBinding`** adds both columns, the `(PaymentAccountId, Active)` index and the FK.
  - Existing secrets stay platform secrets, which is what they verified as before: the platform's default
    account/tenant.
  - The exception is a secret that activation registered (`auto: {Name} activated`). It is bound to the one account
    with that name and provider (compared case-insensitively) whose endpoint is still registered.
  - An ambiguous name, a disabled endpoint or a provider mismatch leaves it a platform secret. Nothing is deactivated.

## Rejected

- **Keep `AdminPolicy` and add only the permission.** The tenant `admin` template held every permission, and a tenant
  can edit its roles, so the permission alone would have been grantable.
- **Require the `master` claim alone.** Nobody carries it yet (ADR-0091). The real platform admin would lose the page,
  and the flow could not be tested end to end until D3. The PDP's `IsPlatformAdmin` is the authoritative fact today;
  `master` is accepted too.
- **Peek at the payload before verifying, then try only the owner's secrets.** That parses an unauthenticated payload
  to choose the key. It also needs a second, per-provider parser, and the owner can still change between peek and
  processing. Checking in the processor, where the owner is resolved, has neither problem.
- **`4xx` for a refused signer.** See the fan-out above.
- **Backfill `Payment.PaymentAccountId` from (tenant, storefront, provider).** A storefront that gained an account after
  settling through the host default would be misattributed. The tenant bound is enough.

## Consequences

- F18 is closed twice over. Only platform staff can register a secret. A tenant's provider-issued endpoint secret, which
  a tenant may know from its own PSP dashboard once accounts carry their own credentials, can change only its own
  tenant's payments, and only its own account's from now on.
- An operator registering a platform secret should know it no longer verifies the payments of accounts with secrets of
  their own. The page's tooltip says so.
- Keep a platform endpoint registered at each PSP: it carries the platform's own payments (renewals, usage charges,
  host-default checkouts) and those of accounts without an active endpoint.
- Pinned by:
  - `WebhookSignatureBindingTests` (unit): the rule; another tenant's account secret books and records nothing, does not
    attach an intent by `order_id`, and does not reverse a dispute; renewal attempts; unknown intents are only deferred;
  - `WebhookSecretAdminTests` (integration):
    - tenant admins of another tenant and of the default tenant get `403 permission_denied` on every route, before the
      step-up, and nothing changes;
    - a platform admin registers and deactivates with a step-up, and both are audited;
    - an account binding needs an account of that provider;
    - end to end through `/webhooks/stripe`: B's secret answers `202` and books nothing, A's books, and rotation keeps
      the old secret working until it is deactivated, after which it is `400`;
  - `WebhookSecretAccountBindingMigrationTests` (scratch-DB migration);
  - `WebhookRegistrationSyncTests` (the secret is the account's; suspend retires it);
  - `StepUpEnforcementTests`;
  - `RbacAndTenancyTests` (platform-only key in no role and not grantable);
  - Playwright `e2e-admin/webhook-secrets.spec.ts`.
