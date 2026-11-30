# 14. Risks & Mitigations

## R-1: Microservices overwhelm a solo developer (scope/abandonment risk)

- **Impact:** High — project stalls before any usable milestone; both learning and business goals fail.
- **Likelihood:** High — this is the single most common outcome of solo microservices builds; the 3–5× premium over a monolith was accepted explicitly.
- **Mitigation:** Phases end at demonstrable milestones (Phase 1 proves all plumbing on trivial features); strict MVP scope file; "simple inside each service" principle; no new infrastructure (k8s, search engines, second rails) before MVP *(honoured; after the MVP the estate grew to 13 services, Kafka, Valkey, Helm/k8s, the LGTM/GlitchTip/Pyroscope stack and skeleton second rails — likelihood/detection should be re-assessed at today's size)*.
- **Detection:** A phase exceeding its estimate by >50%, or weeks passing without a runnable end-to-end demo.
- **Contingency:** Collapse to 3 services (Identity / Commerce / Money) without changing contracts — the capability seams make merging cheaper than splitting. *(Stale at 13 services: today the realistic contingency is merging the extracted services (ADR-0030) back into their origin services — owner to confirm.)*

## R-2: Custom auth ships with a vulnerability

- **Impact:** Critical — credential breach on a real store; legal and reputational damage.
- **Likelihood:** Medium — flows are hand-built by design; the dangerous primitives (Argon2id, token randomness) are library-provided.
- **Mitigation:** Conditions already locked in: vetted crypto libraries only, opaque HttpOnly cookies (no browser JWTs), OWASP ASVS L1 self-audit gate, `IAuthService` seam for full replacement, external review before live traffic.
- **Detection:** ASVS audit findings; dependency scanner alerts; lockout/rate-limit telemetry anomalies.
- **Contingency:** Swap implementation behind `IAuthService` to ASP.NET Identity or a hosted IdP; revoke all sessions (opaque tokens make this a one-table operation).

## R-3: Money state diverges (ledger vs Stripe vs Xero)

- **Impact:** High — real money misaccounted; refunds double-issued or lost; accountant distrust.
- **Likelihood:** Medium — distributed money flows are exactly where eventual consistency bites.
- **Mitigation:** Ledger as single source of truth (append-only, DB-enforced balance); refunds only via saga; webhook inbox dedup; idempotency keys on money endpoints; Xero is write-only downstream, never read back as truth.
- **Detection:** *Planned, **not built**:* an automated daily reconciliation job (ledger vs Stripe balance transactions vs Xero journal; any mismatch alerts). This is a pre-launch item (Appendix B.6, tracker `reconciliation_job_r3`, owner decision 2026-11-30); until it exists, divergence is caught only by the per-flow idempotency/ledger-balance tests and manual review.
- **Contingency:** Reconciliation report identifies the divergent entry; correction is a reversing ledger entry + corrected Xero posting — never an in-place edit.

## R-4: Business blockers never resolve (no entity, no supplier)

- **Impact:** High for the business goal (store can't launch or stock anything); zero for the learning goal.
- **Likelihood:** Medium — registration and supplier contracts are outside the codebase's control.
- **Mitigation:** Everything blocked is isolated behind config/interfaces: test keys, per-storefront currency (ADR-0038/0046), `ITaxStrategy`, `ISupplierImporter`, per-line `FulfilmentType`/`SupplierId` (ADR-0028). The build never waits on the business.
- **Detection:** MVP complete while blockers still open.
- **Contingency:** Project still succeeds as a portfolio/learning artifact; launch tasks remain a documented, bounded checklist (see Appendix).

## R-5: Two-language frontend estate drains focus (Next.js + Blazor)

*Note: there are now three frontends in two languages — the storefront (Next.js) plus Admin and SupplierPortal (Blazor Server).*

- **Impact:** Medium — storefront polish ("great graphic UX" is a stated requirement) or admin usability suffers; context-switching tax.
- **Likelihood:** Medium — backend-focused developer, TypeScript ecosystem churn.
- **Mitigation:** Admin deliberately on Blazor (stays in C#); storefront uses a constrained, conventional stack (App Router + Tailwind with in-repo components, `docs/reference/components.md` — no component library, no exotic state management); UI scope bounded by the ≤ 3-screen checkout and design-system discipline.
- **Detection:** Storefront tasks consistently overrunning; UX goals in §11 failing review.
- **Contingency:** Buy a quality Next.js commerce template for layout/components and keep custom work to data wiring; admin features can fall back to plainer CRUD screens without business harm.
