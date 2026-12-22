# 0099 — Low-severity security: verified email on email-keyed surfaces, re-key on email change, saved-card ownership, ping gate, loopback ports, NetworkPolicies, a real broker account

Status: Accepted — implemented
Area: Identity / Payments / Usage / Entitlement / Catalog / Ops (compose, Helm)
Decided: audit 2026-12-03 remediation, work package E6 (security F-C, F-Q, F-D, F-I, F-J; carried from C4: RabbitMQ guest/guest)

## Context

Five low-severity findings, each re-verified on develop `1d9f81c9`:

- **F-C** Customer `/me` surfaces keyed by tenant + email (entitlements, usage, usage charges, subscriptions) never checked
  `email_verified`. Anyone can register an address they do not own and read (or pay, or configure) what was bought under it as a guest.
- **F-Q** `ChangeEmailAsync` frees the old address but the email-keyed records stay under it, so whoever registers it next owns them.
- **F-D** `StripePaymentProvider.GetPaymentMethodAsync` did not check the method's customer, so a known `pm_` id could be saved to anyone.
- **F-I** Anonymous `POST /api/catalog/ping` wrote a row and published an event per call.
- **F-J** `docker-compose.yml` published kafka, kafka-ui, loki, tempo, mimir, pyroscope, the OTel collector and Grafana on 0.0.0.0, Grafana
  fell back to admin/admin, and the Helm chart had no NetworkPolicy (Identity `/internal/*`, Postgres, RabbitMQ open to every pod).
- Carried from C4: `appsettings.Container.json` hard-codes `amqp://guest:guest@rabbitmq`, and the broker ran the default guest account.

## Decision

1. **F-C — a verified email is required.** `CustomerClaims.RequireVerifiedEmail()` is an endpoint filter on all nine email-keyed
   routes (`/me/entitlements`, `/me/usage` + `/autoload`, `/me/usage-charges` + detail + `/pay`, `/me/subscriptions` + detail + `/pay`). It
   reads the gateway-minted `email_verified` claim (`InternalClaimsMinter`, 5-minute freshness) and answers **403 problem
   `errorCode: email_unverified`**; an anonymous call is still 401 from the policy. A filter, not a change to `TryRead`, because
   `CustomerPaymentMethodEndpoints` also calls `TryRead` to record the vault's email and must keep working. The storefront shows the existing
   "verify your email" notice on My access and on the two pay pages instead of an empty or "not found" page.
2. **F-Q — re-key by event, only for a verified old address.** Identity publishes the additive `UserEmailChanged(TenantId, UserId,
   OldEmail, NewEmail)` in the change's own outbox transaction, **only when the old address was verified** (an unverified one proves
   nothing about who bought under it). Entitlement, Usage and Payments each consume it (`EntitlementEmailChangedConsumer`,
   `UsageEmailChangedConsumer`, `PaymentsEmailChangedConsumer`) and re-key by set-based update — idempotent, so a redelivery changes nothing.
   Usage balances are unique per (tenant, email, meter): a meter the new address already has is left in place and logged, never merged.
   Payments also records the new address on the member's vault (found by user id). Rejected: keying these records by user id —
   guest purchases have no user, the keys are in nine tables across three databases, and an email key is what checkout and dunning use.
   Combined with F-C, the new (unverified) address sees nothing until it is verified.
3. **F-D — ownership is part of the provider's answer.** `SavedPaymentMethodDetails` gains `OwnerProviderCustomerId` (additive, default
   null = the provider does not model ownership: mock adapters). Stripe fills it with the method's customer (`""` = attached to none).
   `Save` refuses (400, `providerPaymentMethodId`) when `!details.BelongsTo(customer.ProviderCustomerId)`.
4. **F-I — the ping is a Development tool.** `PingEndpoints.IsEnabled`: Development (the test hosts too) or `Ping:Enabled=true`; elsewhere the
   route is not mapped (404). `e2e-verify` L-checks and the spine tests run as Development.
5. **F-J — compose.** Every non-public port (kafka, kafka-ui, loki, tempo, mimir, pyroscope, OTLP 4317/4318, Faro 8027, collector health, Grafana)
   binds `127.0.0.1`; only gateway, storefront, admin and supplier portal stay public. The prod overlay requires `GRAFANA_ADMIN_PASSWORD`
   (no `admin` fallback; dev keeps its loopback-only default).
6. **F-J — Helm.** `templates/networkpolicy.yaml`, on in `values-prod.yaml` (`networkPolicy.enabled`), off in dev/kind (their CNI does
   not enforce): ingress default-deny; public fronts open to anyone (the ingress controller is in another namespace); services reachable
   from the fronts, Notifications and each other; Postgres/RabbitMQ/Kafka from those workloads plus backup, pgAdmin, Kafka UI, the exporter
   and the collector; the collector and LGTM backends from any pod here plus `networkPolicy.observabilityNamespace`. Egress is left open (DNS,
   managed Postgres, Stripe, SMTP): pinning it is cluster-specific.
7. **Broker account.** Prod compose: `RABBITMQ_USER`/`RABBITMQ_PASSWORD` (and `GRAFANA_ADMIN_PASSWORD`) join `deploy/.secrets.prod`
   (a file written before them is healed on load, not refused); the prod overlay injects `ConnectionStrings__RabbitMq` into every service and
   Notifications, and Admin's management-API credentials; `launch.sh --env prod` starts the broker first and idempotently syncs the account on
   an existing volume (`RABBITMQ_DEFAULT_*` only seed a fresh one) and deletes `guest`. Helm prod: `rabbitmq.credentialsSecret`
   (`username` + `password`, emitted by `make-secret.sh`) feeds the broker and every service + Notifications, and the render fails without it
   (guard like C2/C4; CI asserts NetworkPolicies, no `guest`, `RABBIT_PASSWORD` on all 14 workloads). Dev keeps guest/guest.

## Consequences

- A freshly registered, unverified customer cannot see subscriptions, usage or access (they could not buy subscriptions anyway: checkout needs
  a verified member). The seeds verify their demo customers (`dev-dummy-data.sh` calls `verify-email`), so the Playwright account specs hold.
- Existing PVC-backed Helm brokers keep the guest user until the operator adds the account (docs/ops/helm-deploy.md); the new Secret is
  required at the next upgrade.
- Old addresses freed before this change keep their orphaned records (nothing to re-key from); F-C hides them from an unverified registrant.
