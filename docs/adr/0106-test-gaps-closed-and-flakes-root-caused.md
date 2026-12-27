# ADR-0106: Test gaps are guarded, not listed by hand; flakes are root-caused, not retried

Status: Accepted (audit E15, quality "Tests" findings + the flakes recorded during the 2026-12 remediation)

## Context
The quality audit found no test projects for the CLI or the Notifications worker, 39+ MassTransit consumers named by no
test, fixed `waitForTimeout` sleeps in the Playwright specs, and `scripts/e2e-verify.sh`'s "list every test" rule
drifted (~58 integration classes and ~38 specs unnamed; the A4 stage runs them wholesale anyway). The remediation also
recorded recurring flakes: `ReadinessOutboxOrderingTests` (2 of 3 locally under load, sometimes 401),
`GuestConversionTests`, `CheckoutOfferGateParityTests` (401 in long runs) and four Playwright specs. The owner's rule is
that every test passes with no gaps.

## Decision
- **Root causes, no retries.**
  - The integration tests minted one 5-minute internal-claims JWT and reused it; the gateway mints one per request.
    `FreshClaimsClient` does the same in tests.
  - `ReadinessOutboxOrderingTests` queues 640 events. A 30 s budget fits one projection, not a backlog, so the test waits
    while consumption progresses (`Eventually.WhileProgressingAsync`) and fails only on a stall.
  - `GuestConversionTests` waited for one of two independently applied attaches and asserted the other. It now waits for both.
  - In Playwright:
    - The supplier-details assertion matched text already on the page, so it now uses the exact confirmation and polls the API.
    - Step-up sat on a live Blazor page through a 61 s wait, so it now leaves the page first.
    - The admin login conflated "signed in" with "circuit rendered", so the two are separate waits with their own budgets.
    - The supplier readiness disclosure now waits for an interactive marker instead of click-until-it-sticks.
- **No fixed sleeps.**
  - Specs wait for conditions: `e2e-support/settle.ts` for images and fonts, `adminLoaded()` for the admin's "Loading…" placeholders, and `expect.poll` for Blazor re-queries that make no browser request.
  - A `waitForTimeout` is allowed only for an observation window or a known server TTL, with `// e2e-sleep-ok: <reason>`.
- **Generated inventory, not hand lists.** We chose a generated check over relaxing the AGENTS.md rule.
  - `scripts/check-test-hygiene.sh --write` writes a block at the end of e2e-verify's COVERAGE CHECKLIST, naming every `*Tests.cs` class (by project and stage) and every spec.
  - `--check`, run by the unit lane as `TestHygieneTests`, fails while the block is stale, and fails on unannotated sleeps.
  - The hand-written A*/L* lines still describe what each feature's tests pin.
- **Every consumer has a test.** `ConsumerTestCoverageGuardTests` scans for `IConsumer<>` and saga classes. Each must be:
  - named in a test; or
  - listed in `CoveredThrough` (a test that drives it end to end, plus evidence the guard checks is still in that file); or
  - listed in `Exempt` with a reason (empty today).
- **New tests.**
  - `src/Cli/tests` runs the built tool as a process against a fake gateway.
  - `src/Workers/Notifications/tests` covers the account and support emails.
  - Consumer tests cover the RMA COGS correction, the Xero refund posting, EU renewal distance sales, order delivered, the storefront carrier clone and the Workflow projections.

## Consequences
- Adding, renaming or removing a test means running `scripts/check-test-hygiene.sh --write`, or the unit lane fails. A new consumer needs a test or a reasoned entry.
- The CLI tests found a real bug: `auth login` replayed the login's `Set-Cookie` from the `HttpClient` cookie container, so the MFA challenge carried `3c_session` twice. The login client now sends only the explicit cookie.
- Recorded, not changed: a per-refund Xero posting that fails is stored as a Failed sync run, and a redelivery does not retry it. Xero is a logging client until launch (ADR-0017), so retrying failed runs is a launch-gate item.

## Amendment (audit E18, 2026-12-27): the remaining flakes
- **MassTransit harness lists are read asynchronously only.** The synchronous `Consumed`/`Published`/`Sent.Select<T>()` deadlocks against the harness's inactivity cancel (a `dotnet-stack` dump showed the unit lane hung 20 minutes in `WorkflowProjectionConsumerTests`). Every call site (16 files) now uses `SelectAsync<T>(…)` or `Any<T>(…)`, and `check-test-hygiene.sh` gains a third rule that fails a synchronous read.
- **A test client of a long synchronous endpoint takes that endpoint's budget.** `CatalogSearchTests` imports with the 5-minute budget the gateway gives `catalog-import`, not HttpClient's 100 s. Under load the import takes 2 minutes.
- **A Playwright check that reads a large table reads it in one `page.evaluate`**, not through one locator round trip per row (`currency-coverage`).
- The `e2e-admin` step-up flake and the ~15-minute local stall after a failure did not reproduce, in 10 repeats, two full runs and five targeted probes. The trace config is unchanged.
