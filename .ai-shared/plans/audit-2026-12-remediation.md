# Audit 2026-12-03 remediation plan

The owner asked on 2026-12-03 for a full read-only audit of `develop` at `b1337fce`, which is also production. Five reviewers covered security, money, messaging, operations and quality. The owner then asked to plan the fixes and execute them **one at a time, in the recommended order, until all are complete**.

This plan is the owning phase plan for every `audit_*` row in `plan_status_executions.md`. **Those rows hold the status; this file holds the scope and evidence.** Re-verify each finding against the current `develop` before fixing it, because the code may have moved since the audit.

The reviewers' detailed reports (finding codes such as "money F6" and "security F-N") are kept only on the owner's machine, in `.claude/audit-2026-12-03/` (excluded from git, because the repository is public). The evidence column below is enough to re-find each issue.

## Progress (2026-12-27)

Phases A–D are done and released (`main` = `dfe9c5f6`, #400). Phase E: E1–E17 are merged to `develop` (not yet promoted; E17 = ADR-0107). A10 is done (PR #379, ADR-0080; it was the residual of A1). Per-row status and PR numbers live in the tracker.

**Closing (E18, the last work package):** the demo seed's Cancelled order is a consistent UUIDv7 copy with its lines, pinned live by e2e-verify L13s; the remaining flakes are root-caused (see the E18 tracker row). With E18 merged, every work package of this plan is done. Still open for the release summary, none of them a work package of this plan:
- **E19 (owner request, after the plan closed): portal labels translated.** Every Admin and SupplierPortal label that fell back to English is translated into de/es/fr/yue/zh (Admin 177 + 9 stale keys, SupplierPortal 132 per locale). The E13 allowlist is gone, the SupplierPortal gets the same strict completeness and placeholder test (A3zz28), and its language switcher offers all six locales (it offered en + fr). The translations are machine-made; a native-speaker review is recommended (yue and zh first).
- **Owner decision: OpenTelemetry 1.21+** (ADR-0107). 1.21 pulls `System.Diagnostics.DiagnosticSource` 11.0.0, a .NET 11-line BCL package, onto the .NET 10 LTS stack; it is deferred and Dependabot-silenced until the owner accepts an 11.x BCL package or the stack moves to the next LTS.
- **Deferred majors** (ADR-0107): the .NET 11 line, Microsoft.OpenApi 3, MassTransit 9 (owner rule: stays on 8.x), Quartz 4, TypeScript 7, ESLint 10, `@opentelemetry/api` 1.10.
- **Release:** E1–E18 sit on `develop`; `develop → test → main` is the owner's call (`test → main` only with the owner's OK).
- **Launch gates, unchanged:** live Stripe/Xero and carrier credentials, an external pen test, a managed cloud cluster.

## Out of scope

These are tracked elsewhere and are not part of this plan:

- the launch gates `reconciliation_job_r3` and `guest_signed_order_links`;
- the parked EU VAT rows `eu_vat_rate_table_tedb_verification` and `tax_p1b_followups_reduced_rates`;
- live Stripe, Xero and carrier credentials, the external pen test and the managed cluster (PRD Appendix B);
- .NET 11 and EF Core 11, which are not LTS (the stack stays on .NET 10 LTS);
- MassTransit 9, which needs a commercial licence decision.

## Decision defaults

The owner can override any of these. Each one is recorded in the PR of the work package that applies it.

| # | Question | Default |
|---|---|---|
| D1 | A payment succeeds for an order that was cancelled, timed out or never created. | Refund it automatically through the ledger path: book the sale, then the refund. Record an audit entry and raise an alert. |
| D2 | An order with recurring lines is fully refunded, or loses a chargeback. | Cancel its subscriptions at once (no further renewals) and revoke the order's entitlements. A partial refund changes nothing. |
| D3 | Stock reservation. | Reserve warehouse stock when checkout starts. Release it on cancel or timeout, and consume it on confirm. If stock is insufficient, refuse with 409 before charging. Dropship and digital lines are not reserved. If the confirmation can't allocate the full quantity, put the order on hold and alert instead of silently dropping the rest. |
| D4 | Shipping amount. | The server resolves the amount from a persisted or signed quote, never from a client amount. The quote must be in the cart's currency, and the flat fallback is per currency (exponent-aware). |
| D5 | Storefront visibility. | `Private` is not public (404 to anonymous callers). `Password` needs a password-gate cookie. `InviteOnly` needs a signed-in, invited member; it behaves like `Private` if no invite model exists. `Preview` is reachable only through a preview token. The WP writes a Working Brief from the PRD first. |
| D6 | Container images for prod Helm. | Publish to GHCR from CI on `test`/`main` pushes only, tagged with the commit SHA. **This is outward-facing: pause and ask the owner before enabling the push.** |
| D7 | Step-up MFA. | Required for refunds, payment accounts, webhook secrets, RBAC changes and admin password resets, within 10 minutes of `auth_time`. |

## Execution protocol

This is the repository harness from AGENTS.md:

- **One work package (WP) at a time, in the order below.** Each WP:
  - is its own branch cut from `develop`;
  - is done by a subagent (the supervisor only orchestrates);
  - is verified per the Definition of Done, plus Playwright when it touches UI or a flow;
  - goes up as a PR with base `develop`, merged with `scripts/pr-merge-on-green.sh` once all four gates are green.
- **In the same PR:**
  - the WP's tracker row (`pending` → `in_progress` → `done`, with the PR number);
  - tests that pin the fix;
  - `scripts/e2e-verify.sh` list updates;
  - an ADR for any architectural decision;
  - API contracts for any endpoint change;
  - a new gotcha in `docs/reference/engineering-gotchas.md` where it applies.
- **Money WPs:** trace the number into refunds, renewals and a second storefront sharing the currency (AGENTS.md Money rule).
- **Additive changes only:** contracts change additively, and every new column or index gets a migration.
- **Releases:**
  - at the end of each phase, run the live suite and `scripts/promote.sh test --wait`;
  - `test → main` only after the owner says yes, asked each time.

## Work packages

### Phase A: money integrity (audit section 1, items 1–9)

| Order | Task_ID | Fix | Findings / evidence |
|---|---|---|---|
| A1 | `audit_a1_shipping_server_side` | **Shipping comes from the server.** Resolve the amount from a server-side quote, check that the quote currency matches the cart, and use a per-currency flat fallback (D4). | money F6, F20; `CheckoutEndpoints.cs:262`, `:18`; `cart-actions.ts:154`; `CheckoutForm.tsx:345,353` |
| A2 | `audit_a2_checkout_storefront_trust` | **The storefront must be real and belong to the tenant.** Checkout and cart summary require a `StorefrontTaxCopy` with a matching tenant that is live and visible, and the gateway header wins over the body. An unknown storefront returns 400 (never 0% tax). | money F17, security F-N; `CheckoutEndpoints.cs:76,97`; `CheckoutGate.cs:106`; `Tax.cs:286` |
| A3 | `audit_a3_durable_checkout_timeout` | **The checkout timeout survives restarts.** Use a durable scheduler for `ExpiryTimeout` (choice recorded in an ADR), plus a sweep that times out `AwaitingPayment` sagas and attempts older than the window. | messaging F1; Ordering `Program.cs:55`; `CheckoutStateMachine.cs:32-48` |
| A4 | `audit_a4_checkout_idempotency` | **A checkout retry never charges twice.** Add an `Idempotency-Key` to checkout that derives the orderId and payment key, so a retry re-attaches. Persist the attempt before authorizing, lock the cart against double submits, and stop claiming "nothing was booked" on a timeout. | money F23, messaging F14; `CheckoutEndpoints.cs:419-604` |
| A5 | `audit_a5_webhook_before_payment_row` | **Early webhooks are retried, not lost.** A webhook for an unknown intent is not marked handled and returns a retryable status, or the Payment row is persisted (Pending) before the PSP call. | messaging F3; `PaymentEventProcessor.cs:72-81`; `AuthorizePaymentConsumer.cs:80-119` |
| A6 | `audit_a6_orphan_late_payment_refund` | **Payments for dead orders are refunded.** Payments consumes `OrderCancelled` and cancels the intent. A success for a cancelled, timed-out or unknown order books the sale and then auto-refunds it (D1). | money F7 (+ the orphan path of F23); `PaymentEventProcessor.cs:103-118` |
| A7 | `audit_a7_rma_refund_tax_attribution` | **RMA refunds include tax and attribute correctly.** On exclusive stores they include each line's tax share. Payments splits the reversal by the refund's lines and shipping (only amount-only refunds are pro-rated), and the last refund takes the tax/shipping remainder. Credit notes must agree with the ledger. | money F11, F12, F3; `OrderSnapshot.RefundableMinor`; `TicketEndpoints.cs:155-184`; `AdminRmaEndpoints.cs:94-134`; `ExecuteRefundConsumer.cs:76-80` |
| A8 | `audit_a8_stock_reservation` | **Stock is reserved at checkout.** Reserve at checkout, release on cancel/timeout, confirm consumes the reservation, and a shortfall goes to hold plus alert (D3). Catalog availability stays a projection. | money F15, messaging F15; `ReservationService.cs` (`ReserveAsync` has no callers); `InventoryItem.cs:99-108` |
| A9 | `audit_a9_product_status_to_ordering` | **Unsellable products can't be bought.** Product status, publication and delete reach Ordering (additive contract fields or a new event). Add-to-cart and checkout refuse inactive, unpublished or deleted products. The price fallback refuses a missing currency instead of using the base price, and the discount uses integer math. | money F8, F9, F10, messaging F2, security F-B; `CartEndpoints.cs:273-335`; `CheckoutEndpoints.cs:143-146,219` |
| A10 | `audit_a10_parcel_server_side` | **Shipping quotes use server-derived parcels.** Derive parcel weight and dimensions and the origin from the cart lines (offers, warehouse) on the server, never from the client | A1 residual (PR #370, ADR-0071) |

### Phase B: security (audit section 2)

| Order | Task_ID | Fix | Findings / evidence |
|---|---|---|---|
| B1 | `audit_b1_auth_rate_limit_client_ip` | **Rate limits key on the real shopper.** Use the real client IP, taken from forwarded headers of trusted proxies only (the storefront server actions forward the shopper IP through a trusted channel), plus a per-account limit. Cover MFA challenge, step-up, verify-email and convert-guest. | security F-H, F-F; `RateLimitPolicy.cs`; `auth-actions.ts:16,66` |
| B2 | `audit_b2_jsonld_xss_sourcemaps` | **No script injection through structured data.** Escape JSON-LD (`<`, `>`, `&`, U+2028/2029) in a shared helper used by every `<script type=application/ld+json>`, with tests. Turn off `productionBrowserSourceMaps`, or upload them privately to GlitchTip only. | security F-K; `products/[slug]/page.tsx:83-87`; `layout.tsx:62,67`; `next.config.ts` |
| B3 | `audit_b3_cookie_security_headers` | **Cookies and headers are locked down.** `Secure` on the session cookie in production (storefront re-set and Identity behind TLS). Add HSTS, CSP (Stripe and Faro allowances), `frame-ancestors`/X-Frame-Options, nosniff and Referrer-Policy. | security F-G; `auth-actions.ts:104-114`; Identity `AuthEndpoints.cs:~65`; `next.config.ts`/`middleware.ts` |
| B4 | `audit_b4_storefront_visibility` | **Hidden stores stay hidden.** Enforce Private, Password and InviteOnly; Preview only through a token; the public config hides non-public stores (D5; Working Brief from PRD first). | security F-M; `Storefront.cs:487-500`; `StorefrontEndpoints.cs:63-107` |
| B5 | `audit_b5_admin_sessions` | **Signing out or resetting really ends sessions.** Admin and SupplierPortal logout revokes the Identity session. An admin password reset revokes sessions and clears lockout, and forces a change at next login. The admin IP allowlist fails closed outside Development (explicit `*` to open). Antiforgery on the login/logout forms. | security F-L, F-O; `Admin/Services/LoginEndpoints.cs:61-65`; `AdminUserService.cs:34-50`; `IpAllowlistMiddleware.cs` |
| B6 | `audit_b6_mfa_step_up` | **Sensitive admin actions really ask for MFA again.** Enforce step-up on sensitive admin operations (D7) through `auth_time`. Step-up wrong codes count toward lockout, one TOTP code works only once, and the TOTP secret is encrypted at rest (with a migration of existing rows). The ASVS doc is corrected. | security F-E; `MfaPolicy.cs:44`; `AuthService.cs:448-470`; `Totp.cs` |

### Phase C: operations (audit section 4, ops items)

| Order | Task_ID | Fix | Findings / evidence |
|---|---|---|---|
| C1 | `audit_c1_backup_restore_dr` | **The data can be backed up and restored.** Per-database backup and restore scripts (bare-run and compose), a Helm CronJob to object storage or a PVC, a runbook with RPO/RTO, and a restore drill check in e2e-verify. | ops 1 |
| C2 | `audit_c2_helm_prod_images_storage` | **The Helm prod values are deployable.** Image repository, tag or digest from the release SHA, and CI image publish (D6, **ask the owner before enabling the push**). Prod uses an external Postgres, or a PVC instead of emptyDir. kubeconform pins this. | ops 2, 3; `values.yaml` `image.tag=local`; `templates/infra.yaml:61` |
| C3 | `audit_c3_core_alerts` | **Outages and money problems raise alerts.** Alert on:<br>• a service, Postgres, RabbitMQ or Kafka being down;<br>• connection saturation, outbox backlog, stuck checkout sagas, ledger imbalance;<br>• payment/refund failure rate, disk/volume space.<br>Make the `_error` queue alert actually work (the rabbitmq metrics must exist), fix the collector-down flap, and give Loki a hard memory limit. | ops 12, 13, 14, 15; `deploy/observability/rules.yml` |
| C4 | `audit_c4_rollback_helm_hardening` | **Releases can be rolled back and pods are hardened.** A rollback runbook (Helm, compose, forward-only migrations). Liveness and startup probes, CPU/memory requests, PodDisruptionBudgets, and a rollout strategy that prevents Quartz double-fire (Recreate, or Quartz persistent store/clustering). | ops 4, 5; messaging Jobs note |
| C5 | `audit_c5_release_tooling_ci` | **Releases and CI don't hang or run unbounded.** `promote.sh` git fetch/push get a timeout and bounded retry (SSH keepalive). Promotion from a tip with skipped heavy gates requires the last code commit's gates to be green. CI gets a concurrency group, `permissions:`, `timeout-minutes`, SHA-pinned actions, dependabot and a kubeconform checksum. Update the rulesets, `REQUIRED` and ADR-0058 if any gate changes. | ops 6, 7, 8 |
| C6 | `audit_c6_dev_env_robustness` | **Dev bring-up fails loudly and stays within limits.** The dev-up catalog import fails loudly after its retries. An explicit `Maximum Pool Size` per service connection string (dev and Helm) fits `max_connections`. | ops 18, 19 |

### Phase D: tenant scoping, before a second tenant admin exists

| Order | Task_ID | Fix | Findings / evidence |
|---|---|---|---|
| D1 | `audit_d1_payments_tenant_binding` | **Payments data is scoped to the admin's own tenant.** `TenantId` on Payment (from `AuthorizePayment.TenantId`, with a backfill). Refunds, ledger reads, payment accounts, supplier payouts and subscriptions check the caller's tenant claim (never a query or body tenant), and the audit is recorded under the order's tenant. A payout creator can't approve their own account. | money F4, F13 tenant part; `AdminEndpoints.cs:172-224`; `PaymentAccountAdminEndpoints`; `SupplierPayoutAdminEndpoints`; `SubscriptionEndpoints.cs:41` |
| D2 | `audit_d2_webhook_secrets_platform_only` | **Only platform staff can change webhook secrets.** Webhook-secret admin is master-only with a permission, step-up and an audit entry, and the Admin UI confirms before deactivating. Per-account secrets are verified against the account that owns the intent (ADR). | money F18; `WebhookSecretAdminEndpoints.cs:12-17`; `WebhookSecretService.cs:20-35` |
| D3 | `audit_d3_admin_tenant_scoping` | **Admin endpoints stay inside the admin's tenant.** Ordering, Catalog and Identity RBAC admin endpoints take the tenant from claims and check `CanActForTenant`. Assigning a role checks the role's tenant, built-in roles are guarded, and PEP permissions are used instead of the bare admin role. | security F-A; `OrdersEndpoints.cs:242-300`; Catalog `AdminEndpoints.cs:110,214,353,362`; `AdminRbacEndpoints.cs:43-150` |

### Phase E: everything else

| Order | Task_ID | Fix | Findings / evidence |
|---|---|---|---|
| E1 | `audit_e1_payments_concurrency` | **Concurrent payment events can't double-book.** A unique ledger reference (partial index for chargeback/reinstate) with duplicate-key handling. Reject refunds on Disputed, Chargeback or Voided payments. Lock the payment row before the provider refund. | money F1, F2, F5 |
| E2 | `audit_e2_usage_metering_concurrency` | **Usage counts stay right under load.** A concurrency token or atomic update on `UsageBalance` with retry, and a unique `(TenantId, ReferenceId)`. The period close is safe against concurrent record calls. | messaging F5; `UsageService.cs:30-75,156-175` |
| E3 | `audit_e3_subscription_renew_safety` | **Subscriptions renew, cancel and refund safely.** The renew endpoint gets a permission, `Idempotency-Key`, a due check (or an explicit bill-early confirm) and an audit in the same unit of work. A late success for a closed period auto-refunds; earlier RequiresAction intents are cancelled; refunded or charged-back recurring orders cancel their subscriptions (D2). | money F13, F14, F21 |
| E4 | `audit_e4_fees_delivered_refunds_dropship` | **Smaller money fixes.**<br>• Stripe fees are posted from the balance transaction.<br>• A refund of a Delivered order updates its status.<br>• Dropship forwarding uses an idempotency key and commits a Pending row first. | money F24, F22, F16 |
| E5 | `audit_e5_missing_admin_audits` | **Every admin change is audited.** Audit entries (same unit of work) for:<br>• Fulfillment inventory, holds, shipments and carriers;<br>• Pricing price POST;<br>• Payments billing schedule and Xero admin;<br>• Identity RBAC set/assign/remove/delete and MFA policy;<br>• Catalog review delete and AssignProduct. | money F19, security F-P, messaging F4 |
| E6 | `audit_e6_security_low` | **Low-severity security fixes.**<br>• Email-keyed `/me` routes require `email_verified`, and an email change re-keys records.<br>• A saved card must belong to the caller's provider customer.<br>• Anonymous ping requires auth or a rate limit.<br>• Compose binds non-public ports to 127.0.0.1, Grafana has no admin/admin fallback, and the Helm chart gets NetworkPolicies. | security F-C, F-Q, F-D, F-I, F-J |
| E7 | `audit_e7_read_model_versioning` | **Old events can't overwrite newer data.** Add an additive `AsOf`/version to the OfferChanged, ProductUpserted, PromotionChanged, StorefrontConfig, SupplierApproval/Warehouse, StorefrontLedgerConfig, Currency and InventoryAvailabilityChanged projections. Apply only newer versions, as the readiness consumers already do. | messaging F6 |
| E8 | `audit_e8_stock_mirror_integrity` | **Catalog's stock copy can't drift.** The product editor stops writing `StockQuantity`. The availability event goes out in the same transaction as the stock change, and an admin republish-availability sweep exists. | messaging F7 |
| E9 | `audit_e9_notifications_durability` | **Notifications survive restarts and send once.** The order → email map is persisted in `notifications_db` (or Email is added to `TrackingAssigned`), and the worker uses the inbox for redelivery dedupe. | messaging F9, F10 |
| E10 | `audit_e10_valkey_timeouts` | **A slow Valkey triggers the fallback, not errors.** Valkey fallbacks also catch `TimeoutException`, with explicit short sync/async timeouts. | messaging F13 |
| E11 | `audit_e11_kafka_lane_honesty` | **The Kafka lane is either fixed or labelled honestly.** Fix the latent stream-lane defects (durable dedupe store, SKIP LOCKED claim, transient retry before dead-letter), or mark the lane unwired in PROJECT_STATE/ADR-0034. The choice is recorded. | messaging F8 |
| E12 | `audit_e12_indexes_paging` | **Order lists stay fast and complete.**<br>• Indexes on Orders `(UserId, CreatedAt)` and `lower(Email)`.<br>• Keyset paging and caps on the customer and admin lists.<br>• The admin UI pages and shows when a list is truncated. | messaging F11, F12; quality pagination |
| E13 | `audit_e13_admin_ui_safety` | **Destructive admin actions ask first.** A confirm step on the 4 destructive admin actions, and admin UI gated by effective permissions (not the coarse role). | quality Blazor |
| E14 | `audit_e14_storefront_ux_seo_a11y` | **Storefront polish.**<br>• SEO: metadata and canonical on home, storefront and search pages; a paged sitemap index with real `lastModified`.<br>• Error and loading pages: themed `not-found.tsx`, plus loading UI for cart, checkout and products.<br>• Accessibility: a skip link, no nested `<main>`, reduced-motion support, fixed contrast.<br>• Translations: the 8 missing keys, a missing-key test, and messages sent to the client per page. | quality storefront |
| E15 | `audit_e15_test_gaps` | **The untested parts get tests.**<br>• Smoke and unit tests for Gateway, Admin, SupplierPortal (bUnit where useful), Cli and the Notifications worker.<br>• Tests for the untested consumers.<br>• Replace `waitForTimeout` sleeps.<br>• Fix the e2e-verify list drift. | quality tests |
| E16 | `audit_e16_docs_drift` | **The docs match the repo.**<br>• AGENTS.md: `.docs/` → `docs/` paths and the tracker row count.<br>• Export the OpenAPI files for Marketing, Pricing, Audit, Workflow, Entitlement and Usage.<br>• Correct PROJECT_STATE. | quality docs |
| E17 | `audit_e17_dependency_updates` | **Dependencies are current.** Patch and minor bumps first. Each major (Next 16, Stripe.net 53, OpenTelemetry 1.21, StackExchange.Redis 3, Quartz 4, Playwright, TypeScript, ESLint) is evaluated, then upgraded or recorded as deferred with a reason. | quality outdated |
| E18 | `audit_e18_seed_monitor_demo_row` | **The demo seed writes a valid order.** `seed-monitor-demo.sh` writes a UUIDv7 id and a consistent tax-inclusive gross. | money L-1 |
| E19 | `audit_e19_i18n_untranslated_labels` | **No portal label falls back to English.** Translate the Admin keys on the E13 allowlist and the missing SupplierPortal keys into all five locales; drop the allowlist; add the SupplierPortal completeness test. | owner request |
