# 13. Future Considerations

Deliberately deferred. Each item lists its trigger — the signal that it's time. *This file lags the code: items struck through or annotated "delivered" have shipped; see [Delivered beyond MVP](./12-implementation-phases.md#delivered-beyond-mvp).*

## Near-term (post-MVP, pre-launch)

| Item | Trigger |
|---|---|
| **Company registration → live mode** | Business decision; unblocks Stripe live keys, real Xero org + OAuth2 client, the home Member State config + TEDB verification for the (largely built) `ITaxStrategy`, privacy policy/imprint |
| ~~**Kubernetes deployment** (kind)~~ — **delivered (ADR-0021)**; managed cluster remains | Helm chart `deploy/helm/3commerce` + observability install set, `kind-deploy` CI gate, kubeconform of dev/prod values. Managed cluster — trigger: company registration / launch |
| **First real supplier importer** | Supplier contract signed; plugs into `ISupplierImporter` (catalog) and `ISupplierOrderProvider` (dropship forwarding, ADR-0028). The dropship-vs-warehouse decision was made by not choosing: both are built per offer (ADR-0028/0049) |
| **Pen test / external security review of Identity** | Before first live customer; `IAuthService` seam exists precisely so a failed audit can swap in ASP.NET Identity or an IdP without redesign |
| ~~**Stripe Tax or OSS-aware `ITaxStrategy`**~~ — **OSS-aware strategy delivered 2026-10-28 (follow-ups to 2026-11-11)** | Shipped as `EuOssTaxStrategy` ([ADR-0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md) P1b and its follow-ups: per-line destination, special VAT territories + Northern Ireland, OSS renewals). The home Member State stays per-storefront configuration until company registration. Still open: reduced-rate categories, re-deciding a subscription's scheme after the threshold is crossed, and the TEDB rate-table verification that gates EU cross-border B2C go-live. A tax engine (Stripe Tax etc.) is revisited only if the rate/category catalogue becomes a burden (ADR-0063 D17) |

## Product enhancements

| Item | Trigger |
|---|---|
| ~~MFA (TOTP)~~ — **delivered (def_1/mt6_10)**; passkeys not built | Passkeys — trigger unchanged. Operator MFA *enrollment* before go-live is a launch gate (Appendix B.3) |
| Social login (Google/Apple) | Conversion data shows registration friction |
| ~~Discounts/promotions engine~~ — **delivered 2026-09** | Shipped as a storefront-wide items discount plus threshold promotions ([ADR-0051](../../adr/0051-threshold-promotions-and-combinability.md)) and coupon codes ([ADR-0052](../../adr/0052-coupon-codes-and-redemption-limits.md)). See [Pricing & promotions](../../help/pricing-and-promotions.md). Still open: category-scoped thresholds, buy-X-get-Y, bulk/generated code batches, gift cards, and "you're $X away" nudges |
| ~~Product reviews & ratings~~ — **delivered** (#131 verified-only reviews + ratings, #154 comments/replies; admin moderation) | — |
| ~~Multi-currency display, then pricing~~ — **delivered** (per-currency shelf prices ADR-0038, currency registry ADR-0046, per-currency ledger ADR-0040) | — |
| Live chat + knowledge base | Ticket volume exceeds solo-operator capacity |
| Polar adapter for a digital line (gift cards, ebooks) — *skeleton delivered behind the registry (ADR-0039; checkout stub); the digital supply axis (entitlements, usage, subscriptions) shipped* | Graduating it to a live rail: concrete digital product planned — Polar cannot process the physical catalog (digital-only MoR) |

## Architecture evolution

| Item | Trigger |
|---|---|
| Dedicated search engine (Meilisearch/Typesense) behind `ISearchProvider` | Relevance/facet complaints or catalog ≫ 100k SKUs; fed by the product events already on RabbitMQ |
| Separate Postgres instances per service | Production load isolation needs; connection-string change only, by design |
| Event sourcing for the ledger | Audit/replay requirements grow; scoped refit of Payments only — never the whole domain |
| Redis: ~~gateway session cache~~ **delivered as Valkey (ADR-0044)**; cart storage in Redis | Cart write volume becomes a measurable bottleneck (cart stays in Postgres) |
| Marketplace capabilities (third-party sellers, Stripe Connect) | Explicit business pivot — known ~3× scope expansion, not drift-in-by-accident |
| **Structured e-invoicing & clearance** (Peppol BIS 3.0, Factur-X/ZUGFeRD, SdI, KSeF, FR PA, VeriFactu) | Selling B2B in BE/PL/FR/DE, any sale in IT, ES VeriFactu (2027) — [ADR-0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md) phase 3 |
| **ViDA digital reporting (intra-EU B2B)** | 1 Jul 2030 |
| **Marketplace / deemed-supplier invoicing** | Only with the marketplace pivot |
| Second payment rail (PayPal/Adyen/Mollie) — *PayPal/Afterpay skeletons exist in the registry, ADR-0039; none live; Adyen/Mollie absent* | Checkout data shows abandoned payments wanting other methods; `IPaymentProvider` seam ready |

## Integration opportunities

- Carrier APIs (rate quotes, label printing) — *carrier seam delivered (`ICarrierRateProvider`/label/tracking, storefront-scoped carriers, quote expiry/revalidation; ADR-0028/0042/0043); real carrier API calls are placeholders awaiting credentials — launch gate*
- Supplier EDI/API order forwarding — *dropship auto-forwarding delivered behind `ISupplierOrderProvider` (Fake-first, ADR-0028) + supplier self-service in the SupplierPortal (ADR-0049); a real EDI/API provider is still open*
- Analytics pipeline (events → warehouse) — *Kafka durable stream lane delivered (ADR-0034) plus Marketing analytics ingestion and the Audit projection; an actual warehouse sink is not built*
- Platform-scale items never listed here but built (multi-tenancy/RLS, RBAC/PDP, SupplierPortal, CLI, Entity, workflow, audit, observability stack, scheduled jobs) are recorded in [Delivered beyond MVP](./12-implementation-phases.md#delivered-beyond-mvp).
