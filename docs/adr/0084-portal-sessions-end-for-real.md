# 0084 — Portal sessions end for real: sign-out revokes, resets force a change, the admin allowlist fails closed

Status: Accepted — implemented
Area: Identity / Admin / Supplier Portal / Storefront / Gateway / deploy / security
Decided: audit 2026-12-03 remediation, work package B5 (security F-L, F-O)
Touches: [0012](./0012-custom-auth-opaque-cookie-internal-claims.md) (opaque sessions), [0019](./0019-blazor-server-admin.md) (admin posture), [0044](./0044-self-hosted-redis-cache-ratelimit-idempotency.md) (session cache), mt6_10 (MFA-pending sessions), [0081](./0081-rate-limits-key-on-the-real-client.md) (auth window, trusted forwarded headers), [0082](./0082-browser-security-headers-and-secure-cookies.md) (cookie policy, antiforgery X-Frame-Options)

## Context

The Admin and Supplier Portal keep the Identity session token as a claim inside their own cookie-auth ticket (ADR-0019).
The audit found four gaps (re-verified on develop f55000bf):

- **Sign-out didn't end the session (F-L).** `/auth/logout` only dropped the local cookie; the `3c_session` token stayed
  valid at Identity for its 14 days. The local ticket used the 14-day sliding default and was never re-checked, so a
  session revoked at Identity (password reset, sign-out elsewhere) kept the portal shell open.
- **An operator password reset kept the attacker in (F-O).** `AdminUserService.ResetPasswordAsync` set a new hash and
  `FailedLoginCount = 0` only: no session revoked, no cache invalidation, `LockoutUntil` left set, and the temporary
  password was never forced to change. The emailed self-service reset already revoked everything.
- **The admin IP allowlist failed open (F-L).** An empty `Admin:AllowedIPs` meant no restriction, and nothing in compose
  or Helm set it.
- **The sign-in forms had no CSRF protection (F-L, Low).** The forms rendered `<AntiforgeryToken />`, but the endpoints
  read the form with `ReadFormAsync`, which never triggers minimal-API antiforgery validation: login CSRF and forced
  sign-out were possible.

## Decision

1. **Sign-out revokes at Identity first.** Both portals' `/auth/logout` POST `/api/identity/logout` through the gateway
   with the cookie's token, then drop the cached verdict and the local cookie (`PortalSession.SignOutAsync`, plumbing in
   `BuildingBlocks.Observability/Blazor`). A sign-in that fails after Identity issued a session (wrong MFA code, not an
   admin) revokes that session too.
2. **The portal never outlives the Identity session.** `AddPortalSessionCookie` replaces the bare `AddCookie`:
   `OnValidatePrincipal` asks Identity `GET /api/identity/session` with the token on every request, cached per token
   (SHA-256 key) for **≤ 60 s** — the same bound as the gateway's introspection cache. 401/403 → `RejectPrincipal` +
   sign-out; a gateway that can't answer (5xx, timeout) keeps the ticket, since every data call needs a live session anyway.
   The ticket idles out after **12 h** (sliding) instead of 14 days. Re-checks happen on HTTP requests (page loads,
   circuit start); within an open circuit every gateway call is already refused for a dead session.
3. **An operator reset ends sessions and forces a change.** `ResetPasswordAsync` — in the same unit of work as its
   (existing) audit entry — sets the temporary hash, clears `FailedLoginCount` **and** `LockoutUntil`, revokes every live
   session of the user, sets the new `User.MustChangePassword` (migration `UserMustChangePassword`, default false), and
   invalidates the user's cached introspections after commit.
   - **A must-change session holds no claims anywhere**, exactly like an MFA-pending one: introspection excludes
     flagged users, and token-keyed operations (MFA enrollment, step-up) refuse it — only the MFA status/challenge and
     the password change admit it. `POST /login` answers 200 `{ passwordChangeRequired: true }` (additive field).
   - **`PUT /password`** `{ currentPassword, newPassword }` (cookie, never MFA-pending): re-proves the current password
     (a wrong one counts toward the login lockout, so a stolen session is no password oracle), refuses an unchanged or
     short one (400 validation problem), then clears the flag and revokes every OTHER session (the caller's carries on,
     now with claims). It doubles as the member's own "change password". The gateway puts it in the tight auth window
     with a per-session account key (`AuthRoute.PasswordChange`, ADR-0081). Security log events 4120–4122.
   - **All three surfaces handle it.** Admin / Supplier Portal: the sign-in parks the token in a Data-Protection-sealed,
     time-limited (10 min), HttpOnly, SameSite=Strict cookie `3c_pwchange` and redirects to `/change-password`
     (temporary + new + confirm); `/auth/change-password` calls Identity and finishes the sign-in (Admin: the role probe
     runs only now — it needs a session with claims). Storefront: the login server action keeps the session cookie and
     redirects to `/account/password?required=1`; the same page is linked from the account page for a voluntary change.
4. **The admin allowlist fails closed.** `AdminIpAllowlist` parses `Admin:AllowedIPs` once at startup: IPs and CIDRs
   (IPv4-mapped IPv6 normalised), `*` = any address (a warning at every start), empty = open **only in Development**,
   otherwise every request is refused (an error at start); a malformed entry stops the start. The client checked is
   `RemoteIpAddress` after `UseTrustedForwardedHeaders` — `X-Forwarded-For` counts only from `ForwardedHeaders:*`
   proxies (ADR-0081). The `/health` probe stays ahead of it. Values: bare-run / compose dev / kind dev = empty
   (Development); `launch.sh --env prod` = `ADMIN_ALLOWED_IPS` defaulting to loopback + RFC 1918 (Docker publishes :5200
   from its bridge), required by `docker-compose.prod.yml`; Helm `admin.allowedIPs` (empty in `values.yaml`, loopback in
   `values-prod.yaml` — the chart has no admin ingress, `kubectl port-forward` arrives from loopback). Documented in
   `docs/ops/secrets.md`.
5. **Antiforgery on every portal form post.** `/auth/login`, `/auth/logout` and `/auth/change-password` bind
   `IFormCollection`, which opts a minimal-API endpoint into `UseAntiforgery` validation: no token = **400** before the
   handler runs. The Supplier Portal's `UseAntiforgery` moved after `UseAuthentication`/`UseAuthorization` (a token
   issued to a signed-in user must validate against that user). The `X-Frame-Options: SAMEORIGIN` antiforgery writes is
   still overwritten to `DENY` by `SecurityHeaders` (ADR-0082).

## Consequences

- Revoking a session anywhere (sign-out, operator reset, self-service reset, password change) closes every surface within
  60 s; the portals cost one cached Identity call per token per minute.
- An operator reset is now the incident response it looks like. Step-up MFA before a reset (plan default D7) is work
  package B6, not this one.
- No backfill: existing users get `MustChangePassword = false`; there is no deployed environment.
- A real deployment that exposes the admin must set `Admin:AllowedIPs` (or `*` deliberately) — an unconfigured one
  refuses everything instead of serving everyone.

## Rejected

- **Shortening the portal cookie to the Identity expiry only** — a revoked session would still keep the shell until
  then; the per-request re-check covers expiry and revocation alike.
- **Re-submitting the login form with the new password** (no parked cookie) — the MFA code would have to be typed again,
  and one-time TOTP codes (B6) would make that fail; it also opens a second session per attempt.
- **Letting the temporary password's session carry claims and only nagging** — the attacker holding a leaked temporary
  password would get a working session.

## Verification

`AdminSessionTests`, `AdminIpAllowlistTests` (src/Admin/tests), `SupplierSessionTests` (src/SupplierPortal/tests) — the
real portal hosts against a fake gateway; `AdminPasswordResetSessionTests` + `AdminUserManagementTests` (integration);
`RateLimitPolicyTests` / `GatewayAuthRateLimitTests` (`PUT /password` in the tight window); e2e-verify A3zz11 + A5; the
admin and supplier Playwright suites sign in through these forms.
