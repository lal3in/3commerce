import { test, expect } from "../e2e-support/fixtures";
import { loginAsAdmin } from "./helpers";
import { capture } from "../e2e-support/screenshots";
import { visuallySettled } from "../e2e-support/settle";

// Captures Blazor admin screenshots for the Operations Wiki into the run archive (never straight into the
// wiki). Run against a live stack, then promote the run once the images look right:
//   GATEWAY_URL=http://localhost:8080 pnpm test:e2e --project=admin -g screenshots
//   node ../../scripts/screenshots/shots.cjs promote <runId>

// "networkidle" is a settle hint, not a gate: the shared fixture stubs the external seed-image hosts so it
// normally arrives at once, but any other request that hangs must cost a few seconds, not the whole test
// (unbounded, it waited out the 60 s test timeout while picsum.photos was down).
const NETWORK_IDLE_MS = 10_000;

async function shot(page: import("@playwright/test").Page, name: string) {
  await page.waitForLoadState("networkidle", { timeout: NETWORK_IDLE_MS }).catch(() => {});
  await visuallySettled(page);
  await capture(page, name, { docName: `admin-${name}.png` });
}

// Data-backed pages (payment accounts, supplier payouts, offers, mission control, security)
// auto-load in OnInitializedAsync from the pre-filled seed tenant once the Blazor circuit
// connects, so allow extra time for the interactive render before capturing.
async function shotInteractive(page: import("@playwright/test").Page, name: string) {
  await page.waitForLoadState("networkidle", { timeout: NETWORK_IDLE_MS }).catch(() => {});
  // The data has loaded once no "Loading…" placeholder is left (a page without one passes at once), then settle.
  await expect(page.getByRole("main").getByText(/^Loading/)).toHaveCount(0, { timeout: 30_000 }).catch(() => {});
  await visuallySettled(page);
  await capture(page, name, { docName: `admin-${name}.png` });
}

test("admin screenshots", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1000 });

  await page.goto("/login");
  await shot(page, "login");

  await loginAsAdmin(page);
  await shot(page, "dashboard");

  for (const [href, name] of [
    ["/orders", "orders"], ["/ledger", "ledger"], ["/rmas", "rmas"],
    ["/entities", "entities"], ["/imports", "imports"], ["/xero", "xero"],
    ["/rbac", "rbac"],
    ["/commerce-ops", "commerce-ops"], ["/catalog", "catalog"],
    ["/currencies", "currencies"],
  ] as const) {
    await page.goto(href);
    await shot(page, name);
  }

  // Newer admin surfaces. These render live data through the interactive Blazor circuit
  // (audit timeline + bus stats on mission control; seed-tenant rows on the commerce pages),
  // so they use the longer interactive wait. Tenant ID is pre-filled to the seed tenant, so
  // the pages self-load — no record is created or deleted (read-only).
  for (const [href, name] of [
    ["/security", "security"],
    ["/payment-accounts", "payment-accounts"],
    ["/supplier-payouts", "supplier-payouts"],
    ["/offers", "offers"],
    ["/promotions", "promotions"],
    ["/mission-control", "mission-control"],
  ] as const) {
    await page.goto(href);
    await shotInteractive(page, name);
  }
});
