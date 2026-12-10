# 0085 — Step-up MFA is enforced: sensitive admin actions need a fresh second factor; TOTP codes work once and are encrypted at rest

Status: Accepted — implemented
Area: Identity / Gateway / Payments / Support / Admin / BuildingBlocks / deploy / security
Decided: audit 2026-12-03 remediation, work package B6 (security F-E), plan default D7
Touches: [0012](./0012-custom-auth-opaque-cookie-internal-claims.md) (opaque sessions, internal claims), [0025](./0025-pdp-pep-dynamic-rbac.md) (PDP/PEP — `PermissionGate`), [0044](./0044-self-hosted-redis-cache-ratelimit-idempotency.md) (session cache), mt6_10 (MFA), [0081](./0081-rate-limits-key-on-the-real-client.md) (auth window), [0084](./0084-portal-sessions-end-for-real.md) (operator password reset, security log 4120–4122)

## Context

Re-verified on develop `7ac39b7a`:

- **Step-up was never enforced.** `Identity.Domain.StepUp.IsSatisfied` had no caller outside its unit test. The gateway
  already minted `auth_time` (the session's `StrongAuthAt`: login challenge, enrolment confirm, step-up) and `amr`, but
  no service read them, so refunds, payment accounts, webhook secrets and RBAC changes needed only the admin role. The
  ASVS self-audit said step-up had shipped.
- **Step-up codes weren't throttled per account.** ADR-0081 already put `/mfa/step-up` in the gateway's tight auth
  window, but `AuthService.StepUpAsync` didn't count wrong codes toward `FailedLoginCount` / lockout (the challenge did).
- **A TOTP code could be replayed** within its ±1-step window.
- **The TOTP secret was plaintext** in `identity."MfaEnrollments"."SecretBase32"`.

## Decision

1. **The gateway mints the step-up facts.** Identity's introspection adds `MfaPosture` (appended to `SessionInfo`):
   `enrolled` (a confirmed factor), `none` (no factor, and the effective MFA policy — platform minimum × tenant — doesn't
   require one for this user) or `required` (no factor, the policy requires one). The gateway mints it as the `mfa`
   claim beside `auth_time`. A token without `mfa` (an older Identity) is treated as "step up first".
2. **One shared PEP: `StepUpGate`** (`BuildingBlocks.Infrastructure.Authz`, plumbing only — two claims and a clock).
   - `enrolled` + `auth_time` within **10 minutes** (`StepUp:MaxAgeSeconds`, ± 30 s skew, a future time is not trusted)
     → allowed;
   - `enrolled` and stale / missing `auth_time`, or no posture → **403** problem+json, `errorCode: step_up_required`
     (+ `action`, `maxAgeSeconds`), security log 4203;
   - `required` → **403** `errorCode: mfa_enrollment_required`, security log 4204;
   - `none` → **allowed with a security-log warning** (4205 `StepUpExempt`, the 12-month stream).
   Endpoints use `.RequireStepUp("<action>")` (an endpoint filter) or, where the rule depends on the body or must follow
   another gate, `DenyUnlessFresh` in the handler. Nothing is cached.
3. **What needs a step-up** (D7): Payments `POST /admin/refunds` (after the `payment.refund` permission, **before** the
   idempotency guard — a refused attempt stores nothing under its key); Support `POST /admin/rmas` when it auto-approves
   (an instant refund) and `POST /admin/rmas/{id}/approve`; payment accounts create / update / make-default / activate /
   suspend / archive; webhook secrets register / deactivate; payout bank-account approve; Identity RBAC role create /
   permissions / delete and membership role assign / remove; operator password reset (ADR-0084). Update and
   make-default joined the D7 list because they re-route money exactly like create/activate. A return REQUEST, deny,
   receipt and disposition move no money and stay as they were.
4. **Operators without a factor follow the MFA policy** (the owner's choice per tenant): if the effective policy requires
   MFA for them (`RequiredForPrivileged` for an admin, `RequiredForAll`), sensitive actions are blocked until they enrol;
   otherwise they are allowed and every such action is logged as a warning. The dev seed admin has no factor and dev's
   policy is `Disabled`, so every existing admin flow and E2E keeps working unchanged. **Production should set
   `Mfa:PlatformMinimum` = 2 (`RequiredForPrivileged`)** — an operational launch item, not code.
5. **Freshness reaches the retry.** A successful step-up invalidates the session's Identity cache entry (ADR-0044), and
   the gateway drops its own ≤ 60 s introspection cache entry for that token after any 2xx `POST /api/identity/mfa/
   step-up | challenge | enroll/confirm`. Enrolment confirm also invalidates the user's other cached sessions (their
   posture changed). Another gateway replica keeps its entry until the TTL — at worst the Admin asks once more.
6. **Step-up counts toward the lockout.** Wrong step-up codes (and replays) increment `FailedLoginCount` and lock the
   account exactly like wrong challenge codes (`AccountLockedOut` factor `step-up`); a locked account can't step up
   (4123 `MfaStepUpRefusedLockedOut`). Recovery codes stay a sign-in fallback only.
7. **A TOTP code works once.** `MfaEnrollment.LastUsedTimeStep` (migration `MfaSecretEncryptionAndReplay`) records the
   step of the last accepted code (enrolment confirm, challenge, step-up); `Totp.VerifyStep` returns the matched step and
   the step is claimed with ONE conditional `UPDATE … WHERE LastUsedTimeStep IS NULL OR LastUsedTimeStep < step`, so a
   code at or before it — also two concurrent requests with one code — is refused (4124 `MfaCodeReplayed`).
8. **Secrets are encrypted at rest.** `TotpSecretProtector` seals the Base32 secret with **AES-256-GCM** (BCL `AesGcm`,
   no hand-rolled primitive) under `Mfa:SecretKey` (32 random bytes, base64url): `totp1.<kid>.<b64url(nonce‖ct‖tag)>`,
   `kid` = SHA-256(key)[..8 hex], the user id as associated data (a sealed secret copied to another user's row doesn't
   open). `Mfa:PreviousSecretKeys` (comma-separated) still opens a rotated key's envelopes. The column is renamed
   `ProtectedSecret`; the **data migration** runs at Identity's start (`MfaSecretSealer`: every plaintext or old-key row
   is re-sealed, idempotent, 4125 `MfaSecretsSealed`) because the key lives in Identity's configuration, not in the
   migrator; verification also re-seals a row on use. Development falls back to a committed dev key; anywhere else a
   missing key or the dev key stops Identity's start. Wired like ADR-0083's key: Helm Secret (`make-secret.sh`),
   `docker-compose.prod.yml` / `launch.sh --env prod`, `rotate-secrets.sh`, `docs/ops/secrets.md` (rotation procedure).
9. **The Admin asks for the code.** `GatewayClient` sends every PUT/POST/DELETE through one loop: a `403
   step_up_required` opens the page's `StepUpDialog` (`role="dialog"`, focus on the code field, `autocomplete=
   one-time-code`) via the circuit-scoped `StepUpPrompt`, posts the code to `/api/identity/mfa/step-up` and re-sends the
   SAME request (body + Idempotency-Key); a wrong code re-opens it with a message (3 attempts); cancel returns the 403 to
   the page, which shows its detail. The dialog is mounted on Orders, RMA queue, Subscriptions, Payment accounts,
   Security, RBAC, Users and Supplier payouts.
10. **E2E.** `POST /api/identity/dev/admins` (mapped only in Development, admin-only) creates a throwaway admin. The
    step-up spec signs it in with its password, enrols it from a second API session (codes from a TS RFC 6238 helper),
    waits out the gateway's 60 s cache, and drives the dialog (wrong code, right code, role created, the delete right
    after needs no second prompt).

The dead `Identity.Domain.StepUp` class is removed; the rule lives in the gate (`StepUpGateTests`).

## Consequences

- A sensitive admin action costs one authenticator code per 10 minutes for an enrolled operator; signing in with MFA
  counts as the first verification.
- Request validation runs before the step-up filter: a malformed body is a 400 before the 403 — harmless, nothing
  changes and nothing secret is revealed.
- Until production raises the platform minimum, an operator without a factor still performs sensitive actions — but each
  one is a security-log warning naming the action and the user.
- No backfill beyond the startup sealing pass: existing enrolments keep working (plaintext rows are read until sealed),
  `LastUsedTimeStep` starts null.
- A lost `Mfa:SecretKey` means every enrolled user must re-enrol; rotation is documented.

## Rejected

- **Asking Identity per sensitive request** (a synchronous "is this session fresh?" call, like the PDP): exact, but every
  service would depend on Identity for every money action; the signed claims plus cache eviction are enough.
- **A separate step-up anchor that sign-in doesn't set**: an operator would be asked right after signing in with MFA.
- **Blocking every operator without a factor regardless of policy**: would break every dev/E2E admin flow and makes the
  tenant MFA policy meaningless; the policy decides, and production should require it.
- **ASP.NET Data Protection for the secret**: its key ring needs shared persistence across Identity replicas and its own
  rotation story; one configured AES-GCM key with a key id matches how the platform already handles its other keys.
- **Encrypting in the EF migration**: the migrator doesn't hold (and shouldn't hold) the key.

## Verification

`StepUpGateTests` (unit lane: window, postures, problem shape, exempt warning, filter order), `StepUpClaimsTests`
(gateway: `mfa` claim, cache eviction), `TotpSecretProtectorTests` + `TotpTests` (Identity), `MfaStepUpTests` (posture,
auth_time refresh, step-up lockout, replay incl. concurrent, sealed secret + migration pass, Identity endpoints before /
after a real step-up), `StepUpEnforcementTests` (every Payments/Support endpoint; refund key not burnt; RMA approval),
`StepUpGatewayClientTests` (Admin retry loop), `IdentityMfaTests` (codes of increasing steps), `SecurityLogTests`,
Playwright `e2e-admin/step-up.spec.ts`.
