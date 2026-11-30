# 9. Security & Configuration

Security is a stated top-level requirement. The custom-auth decision was made knowingly; this section records the conditions attached to it.

## Authentication (customer & admin)

- **Edge:** opaque 256-bit random session token in a `Secure; HttpOnly; SameSite=Lax` cookie. Immune to XSS token theft; trivially revocable (server-side session row). No JWTs in the browser.
- **Gateway:** validates the cookie against Identity's introspection endpoint, caching positive results ≤ 60 s (bounded revocation lag). Invalid/absent → 401 before any service is reached.
- **Internal:** gateway mints a short-lived (≤ 5 min) signed JWT of claims (`sub`, `role`, `sid`, `tenant`, `email_verified`, MFA `amr`/`auth_time`, and `supplier_entity` for supplier-portal logins; ES256-signed) forwarded as a header; services verify signature only — no per-request Identity calls. Signing keys rotated; services hold only the public key.
- **Password storage:** Argon2id from a vetted library, per-user salt, parameters reviewed against current OWASP guidance. **Hand-rolled crypto is prohibited.** All of Identity sits behind `IAuthService` so it can be replaced (e.g. by ASP.NET Identity or an IdP) if an audit fails it — this was the explicit price of building auth custom.
- **Lockout/abuse:** progressive delays per account, per-IP rate limits at the gateway, generic error messages (no user-enumeration), single-use expiring tokens for verification/reset, all sessions revoked on password change/reset.

## Authorization

- Roles + permissions: tenant-scoped, admin-defined RBAC over the code-defined `PermissionRegistry`; decisions by the Identity PDP, enforced by each service's PEP (ADR-0025); the `role` claim remains but authorization is per-permission. Tenant isolation by PostgreSQL RLS + application checks (ADR-0023/0024). *(MVP: `customer`/`admin` roles only.)*
- Admin (Blazor) requires `admin` role **plus** network controls: separate subdomain, IP allowlist.
- Services enforce resource ownership (a customer can only read their own orders/tickets) — never trust the gateway alone.

## Payments security

- Card data **never touches our servers**: Stripe Payment Element tokenizes client-side → PCI **SAQ-A** scope. Raw card handling was explicitly ruled out.
- Webhooks: provider signature verification (secrets from the webhook-secret registry, ADR-0039), event-ID dedup inbox, idempotent handlers.
- Refunds execute only through the saga (Support approval or admin action) — no direct Stripe console workflow, so the ledger can never silently diverge.
- Ledger is append-only; corrections are reversing entries, never updates.

## Network posture

- Only the gateway (and storefront/admin hosts) are publicly reachable; the services, RabbitMQ, Kafka, Valkey and Postgres bind to localhost/private network (the gateway also 404s any `/api/*/health*` path).
- Internal-claims header is stripped from all inbound public requests at the gateway (header-injection defense).
- TLS termination at the edge in any deployed environment.

## Configuration management

| Concern | Mechanism |
|---|---|
| Local secrets | .NET user-secrets per service; `.envrc` (direnv) for shared env vars; `.env*` git-ignored |
| Per-service config | `appsettings.json` (non-secret) + environment variables (secret/env-specific) |
| Currency | Per storefront, from the Entity currency registry (ADR-0038/0046) — **never hardcoded**; `Store:Currency`/`STORE_CURRENCY` survive only as fallbacks |
| Tax | `ITaxStrategy` selected per storefront (rate, inclusive/exclusive, home regime, EU OSS — ADR-0038/0055/0063 P1b) with seller tax identity (ADR-0063 P2) |
| Keys requiring config | Stripe (test) secret + webhook secret; payment-provider account secrets + webhook secrets via the registry (ADR-0039); Xero OAuth client (still pending); email provider key; internal JWT signing key; per-service Postgres connection strings; RabbitMQ, Valkey and Kafka credentials; carrier credentials (`CredentialRef`, ADR-0028); GlitchTip DSNs (ADR-0067); alert SMTP (ADR-0065) |

## Security scope

- ✅ In scope (v1): everything above, plus dependency scanning in CI and a pre-launch self-audit of Identity against OWASP ASVS.
- ❌ Out of scope (v1): social login, passkeys, WAF/DDoS tooling, GDPR self-service deletion/export (manual on request), penetration test (pre-launch task, post-registration). *(MFA/TOTP was on this list and was **delivered post-MVP**, def_1/mt6_10.)*

## Deployment considerations (forward-looking)

- Stripe live keys, Xero production org, and a privacy policy/imprint are **launch gates**, all blocked on company registration.
- Before a managed-cluster go-live (the Helm chart exists but ships no NetworkPolicy/ExternalSecret/SealedSecret yet): secrets via sealed-secrets/external-secrets, network policies replicating the localhost-only posture, per-service service accounts.
