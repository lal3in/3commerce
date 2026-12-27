import { test, expect, type Page } from "../e2e-support/fixtures";
import { adminLoaded, loginAsAdmin } from "./helpers";

const CURRENCIES = ["AUD", "CAD", "CNY", "EUR", "GBP", "USD"];

// Verifies every seeded storefront currency surfaces on the money dashboards. Each page renders a
// per-currency section derived from the distinct currencies in the ledger balances, so all six must show.
test("Dashboard shows every currency's money block", async ({ page }) => {
  await loginAsAdmin(page); // lands on the dashboard
  await adminLoaded(page, /dashboard/i); // ledger balances loaded
  for (const cur of CURRENCIES) {
    // Each currency's card shows money rows like "7,255.85 CNY" — an amount suffixed with the ISO code,
    // distinct from the store-selector option "(CNY)". At least the Revenue row must render per currency.
    await expect(page.getByText(new RegExp(`[\\d.,]+ ${cur}\\b`)).first()).toBeVisible({ timeout: 10_000 });
  }
});

test("Financials shows a P&L section for every currency", async ({ page }) => {
  await loginAsAdmin(page);
  await page.goto("/financials");
  await adminLoaded(page, /financials/i);
  for (const cur of CURRENCIES) {
    // Each currency renders its own P&L/position section with the ISO code as an <h2>.
    await expect(page.getByRole("heading", { name: cur, exact: true }).first()).toBeVisible({ timeout: 10_000 });
  }
});

test("Mission Control shows a revenue tile for every currency", async ({ page }) => {
  await loginAsAdmin(page);
  await page.goto("/mission-control");
  await adminLoaded(page, /mission control/i);
  for (const cur of CURRENCIES) {
    // Revenue is per-currency — one tile per currency, code-prefixed, e.g. "CNY 152.30".
    await expect(page.getByText(new RegExp(`${cur} [\\d.,]+`)).first()).toBeVisible({ timeout: 12_000 });
  }
});

// Reads each entry's DESCRIPTION (unique — it carries the entry/order GUIDs) in row order, from the table
// identified by a distinctive column header, skipping the expandable per-line detail rows (a single colspan
// cell, not a date). We key on the description, NOT the "When" cell: the two surfaces deliberately format
// the timestamp differently (the dashboard feed shows a short "24 Aug 02:22"; the Ledger page shows the full
// "2026-08-24 02:22:02" date/time it added for its date filter — see ledger-filters.spec), so comparing the
// rendered timestamp would couple an ORDER check to incidental formatting. Order of unique descriptions is
// the real invariant. The When cell (present in both formats as \d{2}:\d{2}) still gates out detail rows.
//
// ONE snapshot of the DOM in the page (audit E18). It used to walk the rows through locators — a count plus two
// innerText round trips per row, ~600 for the Ledger page's 200 entries — so on a loaded machine a single poll could
// use up the 30 s budget, leaving the poll with the empty table it read before the entries rendered ("Received: 0",
// E17); and a Blazor re-render between two of those round trips could mix two renders. An empty list = the table is
// not rendered yet.
async function feedRows(page: Page, columnHeader: RegExp): Promise<string[]> {
  return page.evaluate(
    ({ source, flags }) => {
      const header = new RegExp(source, flags);
      const table = Array.from(document.querySelectorAll("table")).find((t) =>
        Array.from(t.querySelectorAll("th")).some((th) => header.test((th.textContent ?? "").trim())),
      );
      if (!table) return [];
      const out: string[] = [];
      for (const row of Array.from(table.querySelectorAll("tbody tr"))) {
        const cells = row.querySelectorAll("td");
        if (cells.length < 2) continue;
        const when = (cells[0] as HTMLElement).innerText.trim();
        if (/\d{2}:\d{2}/.test(when)) out.push((cells[1] as HTMLElement).innerText.trim());
      }
      return out;
    },
    { source: columnHeader.source, flags: columnHeader.flags },
  );
}

// The dashboard's recent-ledger feed and the full Ledger page read the same /ledger/entries endpoint and
// must present entries in the SAME deterministic newest-first order (CreatedAt, then the v7 Id tiebreaker),
// so an operator glancing at the dashboard sees the same top of the ledger as the Ledger page.
test("Dashboard ledger feed matches the Ledger page order", async ({ page }) => {
  await loginAsAdmin(page);
  // Both tables fill asynchronously after the Blazor circuit connects. Fixed sleeps (2.5s / 1.5s) read an
  // EMPTY ledger table whenever the machine was busy — e.g. inside the full live suite — so wait for the
  // rows themselves (bounded) instead of guessing how long the render takes.
  let dash: string[] = [];
  await expect
    .poll(async () => (dash = await feedRows(page, /^entry$/i)).length, { timeout: 30_000 }) // When | Entry | Amount
    .toBeGreaterThan(0);

  await page.goto("/ledger");
  await expect(page.getByRole("heading", { name: /journal entries/i })).toBeVisible();
  let ledger: string[] = [];
  await expect
    .poll(async () => (ledger = await feedRows(page, /reference/i)).length, { timeout: 30_000 }) // When | Description | Reference | ...
    .toBeGreaterThanOrEqual(dash.length);
  // The dashboard shows the newest N; they must be exactly the first N of the Ledger page, in order.
  expect(ledger.slice(0, dash.length)).toEqual(dash);
});
