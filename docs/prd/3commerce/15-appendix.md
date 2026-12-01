# 15. Appendix

## A. Decision log (from the design interview, 2026-06-12)

| # | Decision | Alternatives rejected | Key reason | Superseded / extended by |
|---|---|---|---|---|
| 1 | Dual purpose: learning **and** real business | Pure prototype; buy Shopify | Learning value requires building; business requires production quality | — |
| 2 | Physical goods, large third-party catalog | Small own catalog; digital; services | Owner's business direction | — |
| 3 | Fulfillment undecided → **per-line-item `FulfillmentSource`** | Committing to dropship or warehouse | Cheap to model now, brutal to retrofit | Generalised → typed `FulfilmentType` + `BillingMode` + `SupplierId` via Offers ([ADR-0028](../../adr/0028-product-supply-profiles-composable-supply.md)) |
| 4 | No supplier yet → neutral schema + `ISupplierImporter` + seeded sample data | Waiting for supplier; scraping (rejected outright) | Build never blocks on business | — |
| 5 | **Microservices (6 services)** — distributed-systems learning is the point | Modular monolith (recommended); 3 coarse services; 9+ fine services; entity-per-service | Explicit, informed choice; accepted 3–5× cost | Extended → 13 services (Entity [ADR-0027](../../adr/0027-entity-service-master-data-boundary.md); Marketing/Pricing/Audit/Workflow/Entitlement/Usage [ADR-0030](../../adr/0030-deferred-services-extracted.md)); the rejected "9+ fine services" was in effect adopted later |
| 6 | Services: Identity, Catalog, Ordering(+cart), Payments(+ledger), Fulfillment, Support | Cart as own service (classic mistake); entity decomposition | Capability seams, low coupling | Extended → Entity + six extracted services ([ADR-0027](../../adr/0027-entity-service-master-data-boundary.md)/[0030](../../adr/0030-deferred-services-extracted.md)) |
| 7 | **MassTransit + RabbitMQ**, async-first, EF outbox, sagas | Kafka+event sourcing; sync REST chains; Dapr | Canonical .NET; teaches outbox/saga/idempotency directly | Extended → Kafka added as a second, durable stream lane alongside RabbitMQ ([ADR-0034](../../adr/0034-two-lane-messaging-event-streaming.md)); event sourcing still not used |
| 8 | One Postgres container, **database per service** | Schema-per-service; instance-per-service; shared tables | Hard isolation with one-container ops | Compatible → each DB now uses a named schema ([ADR-0022](../../adr/0022-named-schema-per-service.md)) |
| 9 | Local dev: bare `dotnet run` × N, containers only for infra | .NET Aspire (recommended); full compose; local k8s | Simplest inner loop; k8s deferred to deploy phase | Extended → containerized launch + Helm added alongside bare-run ([ADR-0021](../../adr/0021-containerized-launch.md)); bare-run remains the default |
| 10 | **Next.js SSR storefront** | SPA; Blazor WASM; Razor+htmx | SEO at catalog scale + "great graphic UX" requirement | — |
| 11 | **YARP gateway**, single origin, auth at edge | Next.js BFF; infra-only gateway; per-service CORS exposure | Stays C#; one auth chokepoint; private services | — |
| 12 | **Custom auth**: opaque HttpOnly cookie + internal signed claims; Argon2id via library; `IAuthService` seam | Browser JWTs; per-request Identity calls; plain trusted headers; raw crypto (prohibited) | Revocable, XSS-resistant, teaches both stateful & stateless auth | — |
| 13 | Guest checkout + optional accounts; MFA/social deferred | Forced accounts; full auth suite v1; guest-only | Abandonment data; harden before extending | Superseded in part → MFA/TOTP delivered (def_1/mt6_10); social login still deferred |
| 14 | **Stripe only in v1** behind `IPaymentProvider`; custom **double-entry ledger** as source of truth | Polar as rail (impossible: digital-only MoR, store sells physical goods); dual adapters v1 | One rail until revenue; ledger is the durable learning artifact | Superseded in part → keyed provider registry with Stripe + Mock + Polar/PayPal/Afterpay skeletons, fail-closed modes ([ADR-0039](../../adr/0039-payment-provider-architecture.md)); Stripe remains the only live-capable rail |
| 15 | No legal entity yet → test mode, config currency, `ITaxStrategy`, DAP shipping | Pretending a jurisdiction | Registration is a launch gate, not a build gate | Superseded → per-storefront currency from the Entity registry ([ADR-0038](../../adr/0038-per-currency-shelf-prices-and-tax-entry.md)/[0046](../../adr/0046-currency-registry-and-variable-decimal-money.md)); tax strategy per storefront |
| 16 | "Global day one" = ship worldwide DAP, tax presence at home only | Full multi-jurisdiction tax registrations | Lean-global pattern of small stores | — |
| 17 | **Xero**: nightly summary journals + per-refund detail | Per-order real-time invoices; payout-only; CSV | Accountant-preferred; rate-limit safe (60/min, 5k/day) | Unchanged in design; client is still `LoggingXeroClient` (launch gate B.8) |
| 18 | Support: order-linked tickets + **RMA state machine**, refund saga; no chat/KB | Mailto-only; external helpdesk; full helpdesk | Integrates every service; bounded scope | — |
| 19 | **Blazor Server admin** behind gateway, admin role + subdomain/IP allowlist | Admin in Next.js; Retool-style; curl-only | All-C# internal tooling where Blazor's weaknesses don't matter | — |
| 20 | **Postgres FTS + pg_trgm** behind `ISearchProvider` | Meilisearch/Typesense day one; Elastic; SQL LIKE | No new infra at 10k-SKU scale; swap path preserved | — |
| 21 | **Customer tax invoices** in a dedicated Invoicing service; gapless per-series numbering allocated in the issuing transaction; credit notes only; data-driven jurisdiction profiles ([ADR-0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md), accepted 2026-10-11; in PRD scope 2026-11-15) | Order number as invoice number; DB sequences; invoices in Xero; full outsourcing | EU Art. 226/219/233; FR/ES strict numbering; any-jurisdiction by configuration | — |

*Historical record: rows are kept as decided on 2026-06-12; the last column points to later decisions that superseded or extended them. Post-MVP decisions with product impact (multi-tenancy [0023](../../adr/0023-strict-multi-tenancy.md), RLS [0024](../../adr/0024-tenant-isolation-postgres-rls.md), RBAC/PDP [0025](../../adr/0025-pdp-pep-dynamic-rbac.md), CLI [0026](../../adr/0026-service-accounts-and-cli.md), composable supply [0028](../../adr/0028-product-supply-profiles-composable-supply.md), promotions [0051](../../adr/0051-threshold-promotions-and-combinability.md)/[0052](../../adr/0052-coupon-codes-and-redemption-limits.md), subscriptions [0057](../../adr/0057-subscription-renewal-price-and-introductory-promotions.md), observability [0065](../../adr/0065-self-hosted-lgtm-telemetry-alerting-and-browser-rum.md)) are in `docs/adr/adr_index.md` (ADR-0021 onward).*

## B. Open business blockers (launch gates, not build gates)

1. **Company registration** — country unknown → blocks Stripe live keys, Xero production org, real tax strategy, payout currency, privacy policy/imprint, and the home EU Member State, whose `EU-<MS>` invoicing profile is configured (not coded) once it is known ([ADR-0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md) D2).
2. **Supplier contract** — blocks real catalog data and the first real supplier importer/order provider (dropship and warehouse are both supported per offer, ADR-0028).
3. **Operator MFA enrollment** — the TOTP capability shipped 2026-07-04 (def_1: enrollment + login challenge + step-up; Admin → Security). The remaining gate is operational: every operator account enrolls, and the tenant policy is set to *Required for privileged*, before real tenants.
4. **External penetration test / security review** — the ASVS L1 self-audit (`docs/security/asvs-l1-audit.md`, refreshed 2026-07-11) is not a substitute; run after MFA enrollment and before live traffic.
5. **Live credential swaps + managed deployment** — carrier integrations (AusPost/DHL/FedEx/UPS/StarTrack/PackAndSend placeholders → real API clients + live credentials — the providers are deterministic placeholders today, not sandbox API clients), payment providers graduated Sandbox → Production per ADR-0039 (fail-closed mode guards already enforce this), fresh per-environment secrets (BL-11 rotation), and a managed cluster for the Helm chart (ADR-0021).
6. **Daily reconciliation job (risk R-3) — not built.** Ledger vs Stripe balance transactions vs Xero journal, alerting on any mismatch. Owner decision 2026-11-30: a launch gate. Tracker row `reconciliation_job_r3`.
7. **Guest signed order/ticket links — not built.** Guests currently have only the anonymous order-status page (`GET /orders/{id}/status`); order detail and support self-service need an account. Signed links letting a guest view an order/ticket are a launch gate (owner decision 2026-11-30). Tracker row `guest_signed_order_links`.
8. **Real Xero OAuth2 client** — a code swap from `LoggingXeroClient` (not only a Xero org); until then the "OAuth2 app / visible in the demo org" claims in §§ 4, 11, 12 are not yet true.
9. **Real alert-email recipient** — `deploy/observability/alerting.env` carries the placeholder `test@test.com` (ADR-0065).
10. **EU VAT rate table verified against the Commission's TEDB** before any EU cross-border B2C sales (tracker `eu_vat_rate_table_tedb_verification`); parked until EU-market entry, adviser brief: [`docs/reference/eu-vat-adviser-brief.md`](../../reference/eu-vat-adviser-brief.md).
11. **Invoicing phase 1** (FR-14–17, [ADR-0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md)) before go-live in any jurisdiction where tax invoices are required.

## C. Key external dependencies

| Dependency | Docs |
|---|---|
| MassTransit (sagas, EF outbox) | https://masstransit.io/documentation |
| YARP | https://microsoft.github.io/reverse-proxy/ |
| Stripe Payment Intents / webhooks | https://stripe.com/docs/payments/payment-intents · https://stripe.com/docs/webhooks |
| Xero Accounting API (rate limits, journals) | https://developer.xero.com/documentation/ |
| Npgsql / EF Core PostgreSQL | https://www.npgsql.org/efcore/ |
| Postgres FTS + pg_trgm | https://www.postgresql.org/docs/current/textsearch.html |
| OWASP ASVS / password storage guidance | https://owasp.org/www-project-application-security-verification-standard/ |
| OpenTelemetry .NET | https://opentelemetry.io/docs/languages/dotnet/ |
| *Added post-MVP:* Kafka/Confluent.Kafka (ADR-0034), Valkey (ADR-0044), Grafana LGTM/Faro, GlitchTip, Pyroscope (ADR-0065..0068), Helm/kind (ADR-0021), Playwright | see the ADRs |

## D. Related repository artifacts

- `docs/prd/PRD.md` — index (this PRD's hub)
- `.envrc` / direnv — local env var management (already present)
- Repo layout — see `AGENTS.md` § "Project Structure" (maintained); [06-architecture.md](./06-architecture.md) now only points there
- `.ai-shared/PROJECT_STATE.md` (what is built / deferred / open), `docs/reviews/prd-vs-implementation.md` (conformance review), `docs/adr/adr_index.md` (all ADRs)

## E. Glossary

| Term | Meaning here |
|---|---|
| **RMA** | Return Merchandise Authorization — the structured return/refund request flow |
| **Saga** | Long-running multi-service flow coordinated by a MassTransit state machine with compensation |
| **Outbox** | Transactional pattern: DB write and event publish commit atomically, relayed afterward |
| **MoR** | Merchant of Record — platform (e.g. Polar) that legally resells and handles tax; digital goods only |
| **DAP** | Delivered At Place — Incoterm: customer pays import duties; how v1 ships worldwide |
| **SAQ-A** | Lightest PCI DSS scope — card data never touches our servers (Stripe Elements) |
| **Credit note** | Amending document referencing an issued invoice (EU Art. 219) |
| **OSS/IOSS** | EU One-Stop-Shop schemes |
| **VIES** | EU VAT-ID validation service |
| **EN 16931** | EU semantic e-invoice standard |
