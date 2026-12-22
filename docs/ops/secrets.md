# Secrets & rotation (BL-11)

3commerce ships **development-only** secrets in the repo so a fresh clone runs with zero
setup. Every non-Development environment must replace them. The code enforces this: the
Gateway (when minting) and every service (when configuring auth) **refuse to boot outside
Development if they are still configured with the committed dev ES256 key**
(`DevSecretGuard` / the inline check in `InternalClaimsMinter`).

## The secrets

| Secret | Config key | Held by | Committed dev value |
|--------|-----------|---------|---------------------|
| Internal-claims **private** key (ES256) | `InternalAuth:PrivateKey` | Gateway only | `src/Gateway/appsettings.json` |
| Internal-claims **public** key (ES256) | `InternalAuth:PublicKey` | every service | `src/Services/*/appsettings.json` |
| Seed-admin password | `Identity:SeedAdmin:Password` | Identity (dev seeder) | `src/Services/Identity/Api/appsettings.json` |
| Client-IP signing key (HMAC, ADR-0081) | `ClientIp:SigningKey` (.NET) / `CLIENT_IP_SIGNING_KEY` (storefront) | Gateway (verifies) + Storefront, Admin, Supplier Portal (sign) — one shared value | code default `TrustedClientIp.DevSigningKey` in Development only (also `scripts/lib/client-ip.sh`, Helm `clientIp.devSigningKey`); **ignored outside Development** |
| Storefront access-token key (HMAC, ADR-0083) | `StorefrontAccess:SigningKey` | Catalog (mints + verifies password / preview tokens) + Ordering (verifies) — one shared value | code default `StorefrontAccessToken.DevSigningKey` in Development only; **ignored outside Development** (no key = password-protected and preview-only stores stay closed, logged at startup) |
| TOTP-secret key (AES-256-GCM, ADR-0085) | `Mfa:SecretKey` (+ `Mfa:PreviousSecretKeys` while rotating, comma-separated) | Identity (seals and opens every enrolled authenticator secret) | code default `TotpSecretProtector.DevKey` in Development only; **outside Development a missing key (or the dev key) stops Identity's start** |
| Per-service DB role password (audit C4, ADR-0090) | `ConnectionStrings:Database` (env `ConnectionStrings__Database`) | each DB-owning service + its migrate init-container | committed `<svc>_dev` in `appsettings*.json` / `init-databases.sql` (Development). **Helm outside Development: the render fails without `database.passwordsSecret`** (Secret `3commerce-db-passwords`, one key per service); `deploy/helm/make-secret.sh --db` mints it and the matching `ALTER ROLE` SQL |
| RabbitMQ credentials (audit E6, ADR-0099) | `ConnectionStrings:RabbitMq` (env `ConnectionStrings__RabbitMq`) | each service + Notifications (+ the broker itself, `RABBITMQ_DEFAULT_USER/PASS`) | committed `guest/guest` in `appsettings*.json` (Development only). **Compose prod:** `RABBITMQ_USER` + `RABBITMQ_PASSWORD` in `deploy/.secrets.prod`, synced onto the broker by `launch.sh` (guest deleted). **Helm outside Development: the render fails without `rabbitmq.credentialsSecret`** (Secret `3commerce-rabbitmq`: `username` + `password`, emitted by `deploy/helm/make-secret.sh`) |
| Stripe API key | `Stripe:SecretKey` | Payments | _empty_ (keyless dev runs LocalMock) |
| Stripe webhook signing secret (config fallback) | `Stripe:WebhookSecret` | Payments | _unset_ |
| Polar access token | `Polar:AccessToken` | Payments | _unset_ |
| PayPal REST credentials | `PayPal:ClientId` / `PayPal:Secret` | Payments | _unset_ |
| Afterpay merchant credentials | `Afterpay:MerchantId` / `Afterpay:SecretKey` | Payments | _unset_ |
| Publishing preview-link signing secret | `Publishing:PreviewSecret` | Marketing | code fallback `dev-preview-secret` |
| RabbitMQ management API credentials | `MessageBus:ManagementUser` / `MessageBus:ManagementPassword` | Admin (Mission Control bus stats) | code fallback `guest`/`guest`; compose prod sets them to the broker account |
| Grafana admin password | `GRAFANA_ADMIN_PASSWORD` (compose env) | observability profile | dev: fallback `admin` on a 127.0.0.1-only port; **compose prod: required** (`deploy/.secrets.prod`, minted on first prod launch / healed into an older file) |

Every `_unset_` / fallback row is **env-var injected per deployment** (`Stripe__SecretKey`,
`PayPal__ClientId`, `Publishing__PreviewSecret`, `MessageBus__ManagementPassword`, …) and
never committed — the same rule as the rotated keys below.

The private/public keys are a single keypair: the Gateway signs the short-lived
`X-Internal-Claims` JWT with the private key; services verify it with the public key
(ADR-0012). They must be rotated **together**.

> The committed dev keypair is public, so anyone with the repo could mint admin tokens.
> That is acceptable for local dev and unacceptable anywhere else.

## Rotating

```bash
scripts/rotate-secrets.sh production   # prints fresh keys + admin password as env vars
```

The script generates a new P-256 keypair and a random admin password and prints
ready-to-paste environment variables (it writes nothing). Then:

1. Store the values in your secret manager (never commit them).
2. Inject them as environment variables — ASP.NET maps `__` to config nesting, e.g.
   `InternalAuth__PrivateKey`, `InternalAuth__PublicKey`, `Identity__SeedAdmin__Password`,
   `ClientIp__SigningKey` (+ the same value as the storefront's `CLIENT_IP_SIGNING_KEY`), `StorefrontAccess__SigningKey`,
   `Mfa__SecretKey`.
   Env vars override `appsettings.json`, so the committed dev values are shadowed.
3. Give the **private** key only to the Gateway; give the **public** key to every service. Give the client-IP
   signing key to the Gateway, Admin, Supplier Portal and storefront. A host without it doesn't fail: the gateway then
   keys every storefront shopper on the storefront server's address (one shared auth window) and logs
   `Signed client IPs are not trusted` at startup — fix it, don't ignore it (ADR-0081). Give the storefront access-token
   key to Catalog and Ordering (ADR-0083); without it password-protected stores and preview links never open. Give the
   TOTP-secret key to Identity only (ADR-0085). **To rotate it**, set the new value as `Mfa__SecretKey` and the old one as
   `Mfa__PreviousSecretKeys`, restart Identity once (its startup pass re-seals every stored secret — log event 4125
   `MfaSecretsSealed`), then drop the old key. Losing the key outright locks every enrolled user out of MFA.
4. Rotate the Postgres/RabbitMQ credentials in the connection strings too (compose prod: `rotate-secrets.sh --launch-env` rotates the RabbitMQ + Grafana passwords with the rest and `launch.sh --reuse` re-syncs the broker account; Helm: re-run `make-secret.sh`, then in the broker `rabbitmqctl change_password`). **Helm**: `deploy/helm/make-secret.sh --db`
   (with `DB_ROLES_SQL=/secure/path` to capture the SQL) emits a fresh `3commerce-db-passwords` Secret and the
   `ALTER ROLE <svc>_svc PASSWORD '…'` statements. Order: run the SQL on the database, `kubectl apply` the Secret, then
   `kubectl rollout restart deploy` (pods read the password at start; a pod keeps working on its open connections until
   then, new connections with the old password fail). Passwords are hex — keep them free of `;` and `=`.
5. Set `ASPNETCORE_ENVIRONMENT` to a non-Development value (`Production`, `Staging`, …).
6. Set the admin console's network allowlist `Admin:AllowedIPs` (env `Admin__AllowedIPs`, ADR-0084): it **fails
   closed** outside Development — empty refuses every admin request (logged as an error at startup).

   | Deployment | Value | Where |
   |---|---|---|
   | bare-run / compose dev / kind dev (Development) | empty = no restriction | — |
   | `scripts/launch.sh --env prod` (local prod rehearsal) | `127.0.0.1,::1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16` by default (Docker publishes :5200 from its bridge) | `ADMIN_ALLOWED_IPS` env, passed by `docker-compose.prod.yml` |
   | Helm prod | `127.0.0.1,::1` — the chart has no admin ingress; operators use `kubectl port-forward svc/admin`, which arrives from loopback | `admin.allowedIPs` in `values-prod.yaml` |
   | a real host exposing :5200 / an admin ingress | the operators' public IPs / office or VPN CIDRs | `ADMIN_ALLOWED_IPS` / `admin.allowedIPs` |

   `*` opens it to any address on purpose (a warning at every startup). The address checked is the real client: behind
   a reverse proxy or ingress, list that proxy in `ForwardedHeaders:KnownProxies` / `KnownNetworks` (ADR-0081), or every
   request is judged by the proxy's own address. A malformed entry stops the start.

## The containerized prod stack (`scripts/launch.sh --env prod`)

`launch.sh --env prod` generates its own key set — ES256 keypair, admin password, client-IP key, storefront-access key,
MFA key — and keeps it in **`deploy/.secrets.prod`** (`PROD_SECRETS_FILE` overrides; mode 600, git-ignored and excluded
from every Docker build context; `scripts/lib/prod-secrets.sh`, audit C5):

| Launch | Keys |
|---|---|
| first `--env prod` launch (no file yet) | minted and saved (a warning names the risk if the Postgres volume already holds MFA-enrolled users) |
| `--reuse` (the default) | **loaded from the file**, so sessions, enrolled MFA and password-store/preview links survive the relaunch |
| `--fresh` | minted and saved; the database is dropped too, so nothing sealed with the old keys remains |
| a damaged file (a key missing, an unreadable keypair) | the launch **refuses**: restore it, or start over with `--fresh`. It is never silently re-minted |

Before audit C5 every launch minted a new set: every session ended, and Identity could no longer open TOTP secrets
sealed with the previous `Mfa__SecretKey` (ADR-0085), which meant MFA re-enrolment for everyone.

**Back the file up with the database.** Losing it is like losing the MFA key: every enrolled user re-enrols.

**Rotating it** (keeps the data):

```bash
scripts/rotate-secrets.sh --launch-env                       # new keys; old MFA key kept as MFA_PREVIOUS_SECRET_KEYS; old file → .bak
scripts/launch.sh --reuse --env prod                         # sessions end; Identity re-seals every TOTP secret (log event 4125 MfaSecretsSealed)
scripts/rotate-secrets.sh --launch-env --drop-previous-mfa   # once 4125 is logged
scripts/launch.sh --reuse --env prod
```

`docker-compose.prod.yml` passes `MFA_PREVIOUS_SECRET_KEYS` to Identity as `Mfa__PreviousSecretKeys`. Delete the `.bak`
copy once the relaunch is healthy.

## Verifying the gate

With a non-Development environment and the dev key still in place, startup fails fast:

> Refusing to start with the committed development InternalAuth key outside Development.
> Rotate per-environment secrets (docs/ops/secrets.md) …

Covered by `DevSecretGuardTests` (Identity unit tests).

## Key rotation on a running system

Because verification uses only the public key, rotate with a brief overlap:

1. Deploy services trusting the **new** public key (add alongside the old if you support
   multiple — v1 holds a single key, so schedule a short maintenance window instead).
2. Switch the Gateway to the new private key.
3. Old internal-claims JWTs expire within 5 minutes (the mint lifetime), so in-flight
   requests drain quickly.

## Payment modes — expected environment per mode (ADR-0039)

`Payments:Mode` is the host-level ceiling (`LocalMock` | `Sandbox` | `Production`); the
resolved runtime mode fails closed. Two boot guards enforce the posture, mirroring
`DevSecretGuard`:

- **`PaymentModeGuard`** — a non-Development host refuses to boot with
  `Payments:Mode=LocalMock` or `Payments:AllowMockEmail=true`. An **absent**
  `Payments:Mode` outside Development defaults to Production, so no committed container or
  Helm config can enable the mock/email path by omission (`appsettings.Container.json`
  carries no `Payments` section; the Helm chart injects none).
- **`PaymentSecretResolver`** — Sandbox/Production hosts refuse to run without
  mode-appropriate credentials, and refuse a credential whose prefix contradicts the mode
  (a live Stripe key under Sandbox, a test key under Production).

| Mode | `ASPNETCORE_ENVIRONMENT` | Required env | Notes |
|------|--------------------------|--------------|-------|
| LocalMock | `Development` only | none | Default in Development (`appsettings.Development.json`); mock adapter, offline, TEST-ONLY payload email to `Payments:MockEmailTo`. |
| Sandbox | any | `Payments__Mode=Sandbox` + **test** credentials (`Stripe__SecretKey=sk_test_…` / `rk_test_…`, or `Polar__AccessToken`, `PayPal__ClientId`+`PayPal__Secret`, `Afterpay__MerchantId`+`Afterpay__SecretKey`) | Only Test-mode accounts resolve; sandbox base URLs are hardcoded per provider (`{Provider}:BaseUrl` overrides). |
| Production | non-Development | `Payments__Mode=Production` (or unset) + **live** credentials (`sk_live_…` / `rk_live_…`) | Only Live-mode accounts resolve; the mock adapter is unreachable. |

## Webhook signing secrets — registry vs config fallback

Webhook verification (`/webhooks/{provider}`) resolves secrets from the **database
registry** (`payments.WebhookSecrets`, managed via the Payments admin endpoints), newest
first; when a provider has **zero active rows** it falls back to the legacy config key
(`Stripe:WebhookSecret` — Stripe only). Dev therefore works with zero rows and no secret.

Rotation (zero-downtime, both secrets verify during overlap):

1. Create the new secret row (admin endpoint) while the old one is still active.
2. Cut the provider's webhook endpoint over to the new signing secret.
3. Deactivate the old row. Rows are masked in list output; raw values are never re-shown.
