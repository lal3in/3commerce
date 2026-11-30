# PRD: 3commerce — Distributed E-Commerce Platform

- **PRD:** 3commerce — microservices e-commerce platform (storefront, custom auth, ledger-backed payments, RMA support, Xero sync)
- **Status:** MVP on dev/test rails, since extended into a multi-tenant platform (see [Delivered beyond MVP](./3commerce/12-implementation-phases.md#delivered-beyond-mvp)) — conformance A (21/21 original FR/NFR met — `docs/reviews/prd-vs-implementation.md`, refresh 2026-07-11; FR-14–17 / NFR-9–11 (tax invoicing, ADR-0063) not met yet). Pending external review & launch gates (see [Appendix B](./3commerce/15-appendix.md#b-open-business-blockers-launch-gates-not-build-gates)).
- **Scope change 2026-11-15 (owner approval):** customer tax invoices + credit notes are in post-MVP scope ([ADR-0063](../adr/0063-customer-tax-invoices-and-credit-notes.md) § 14) — §§ 4, 6, 11 (FR-14–17, NFR-9–11, not met yet), 13 and 15 updated. Phase-0 prerequisites delivered; the Invoicing service (phase 1) is not built yet.
- **Owner:** lehn
- **PRD refresh 2026-11-30 (owner approval):** the original MVP scope lists are kept as a historical record; items shipped since are annotated inline and summarised in [Delivered beyond MVP](./3commerce/12-implementation-phases.md#delivered-beyond-mvp). The decision log (Appendix A) gained a "Superseded / extended by" column. Appendix B gained launch gates (reconciliation job, guest signed order links, real Xero client, alert recipient, TEDB verification, Invoicing phase 1, carrier clients).
- **Last updated:** 2026-11-30 (owner-approved PRD refresh: facts fixed, shipped scope annotated, launch gates added)

---

## Table of Contents

> **Do NOT auto-load ANY of the files in the Table of Contents** (load only if the task depends on that specific section's requirements).

| # | Section | File |
|---|---------|------|
| 0 | TL;DR | [00-tldr.md](./3commerce/00-tldr.md) |
| 1 | Executive Summary | [01-executive-summary.md](./3commerce/01-executive-summary.md) |
| 2 | Mission | [02-mission.md](./3commerce/02-mission.md) |
| 3 | Target Users | [03-target-users.md](./3commerce/03-target-users.md) |
| 4 | MVP Scope | [04-mvp-scope.md](./3commerce/04-mvp-scope.md) |
| 5 | User/Flow Stories | [05-user-stories.md](./3commerce/05-user-stories.md) |
| 6 | Core Architecture & Patterns | [06-architecture.md](./3commerce/06-architecture.md) |
| 7 | Tools/Features | [07-tools-features.md](./3commerce/07-tools-features.md) |
| 8 | Technology Stack | [08-technology-stack.md](./3commerce/08-technology-stack.md) |
| 9 | Security & Configuration | [09-security-configuration.md](./3commerce/09-security-configuration.md) |
| 10 | API Specification | [10-api-specification.md](./3commerce/10-api-specification.md) |
| 11 | Success Criteria | [11-success-criteria.md](./3commerce/11-success-criteria.md) |
| 12 | Implementation Phases | [12-implementation-phases.md](./3commerce/12-implementation-phases.md) |
| 13 | Future Considerations | [13-future-considerations.md](./3commerce/13-future-considerations.md) |
| 14 | Risks & Mitigations | [14-risks-mitigations.md](./3commerce/14-risks-mitigations.md) |
| 15 | Appendix | [15-appendix.md](./3commerce/15-appendix.md) |

---

### 0. TL;DR
Read when you need the one-page picture of what is being built and why.
Path: `docs/prd/3commerce/00-tldr.md`

### 1. Executive Summary
Read for product overview, value proposition, and the MVP goal statement.
Path: `docs/prd/3commerce/01-executive-summary.md`

### 2. Mission
Read when a design decision needs to be checked against the project's core principles.
Path: `docs/prd/3commerce/02-mission.md`

### 3. Target Users
Read when designing UX flows or prioritizing features — defines shopper, admin, and the builder personas.
Path: `docs/prd/3commerce/03-target-users.md`

### 4. MVP Scope
Read before starting ANY feature work — the authoritative in/out-of-scope checklist.
Path: `docs/prd/3commerce/04-mvp-scope.md`

### 5. User/Flow Stories
Read when implementing a customer- or admin-facing flow (checkout, RMA, account, admin actions).
Path: `docs/prd/3commerce/05-user-stories.md`

### 6. Core Architecture & Patterns
Read before any cross-service work — service boundaries, messaging, sagas, data ownership, repo layout.
Path: `docs/prd/3commerce/06-architecture.md`

### 7. Tools/Features
Read when implementing a specific service — detailed per-service feature specifications.
Path: `docs/prd/3commerce/07-tools-features.md`

### 8. Technology Stack
Read when adding dependencies, scaffolding projects, or choosing libraries.
Path: `docs/prd/3commerce/08-technology-stack.md`

### 9. Security & Configuration
Read before touching auth, secrets, tokens, payments handling, or environment config.
Path: `docs/prd/3commerce/09-security-configuration.md`

### 10. API Specification
Read when adding/changing gateway routes or public endpoints — naming and payload conventions live here.
Path: `docs/prd/3commerce/10-api-specification.md`

### 11. Success Criteria
Read when validating a milestone — numbered FR/NFR requirements with measurable checks.
Path: `docs/prd/3commerce/11-success-criteria.md`

### 12. Implementation Phases
Read when planning the next chunk of work — build order, deliverables, validation per phase; also the "Delivered beyond MVP" summary of the platform expansion.
Path: `docs/prd/3commerce/12-implementation-phases.md`

### 13. Future Considerations
Read when tempted to build something not in MVP scope — it probably belongs here.
Path: `docs/prd/3commerce/13-future-considerations.md`

### 14. Risks & Mitigations
Read at phase boundaries and when an identified risk seems to be materializing.
Path: `docs/prd/3commerce/14-risks-mitigations.md`

### 15. Appendix
Read for external references, business blockers, and the decision log from the design interview.
Path: `docs/prd/3commerce/15-appendix.md`
