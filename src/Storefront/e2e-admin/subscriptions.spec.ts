import { test, expect, type APIRequestContext } from "../e2e-support/fixtures";
import { loginAsAdmin } from "./helpers";
import { capture } from "../e2e-support/screenshots";

const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";
const TENANT_ID = "00000000-0000-0000-0000-000000000001";
type Sub = { id: string; status: string; currentPeriodEnd: string; renewals?: unknown[] };

async function periods(request: APIRequestContext, id: string): Promise<number> {
  const detail = await request.get(`${GATEWAY}/api/payments/admin/subscriptions/${id}?tenantId=${TENANT_ID}`);
  expect(detail.ok(), `subscription detail: ${detail.status()}`).toBeTruthy();
  return ((await detail.json()) as Sub).renewals!.length;
}

// Subscriptions management (mt7_3): the operator page lists recurring subscriptions with their status
// and a per-row renewal history. This asserts the page renders with its localized table headers, and —
// when the environment has seeded subscriptions — that a color-coded status shows.
test.describe("Subscriptions", () => {
  test("page renders the table with localized headers and a status", async ({ page }) => {
    await loginAsAdmin(page);
    await page.goto("/subscriptions");
    await expect(page.getByRole("heading", { name: /subscriptions/i })).toBeVisible();

    // The table (with its header row) always renders once the Blazor circuit connects — the tbody is
    // simply empty when there are no subscriptions. Wait for the thead across the pre-circuit window.
    await expect(page.locator("table thead")).toBeVisible({ timeout: 30_000 });

    // Localized column headers are present regardless of row count (real coverage even on an empty seed).
    // Storefront sits between Subscriber and Product, so a subscription's owning store is visible.
    for (const header of [/subscriber/i, /storefront/i, /product/i, /status/i, /billing cycle/i, /current period/i]) {
      await expect(page.getByRole("columnheader", { name: header })).toBeVisible();
    }

    // No rows in this environment (e.g. an import-only CI seed) — the row-level assertions below don't
    // apply, so stop here after verifying the page + headers render.
    test.skip((await page.locator("table tbody tr").count()) === 0, "no subscriptions in this environment");

    // At least one row shows one of the known (localized-EN) statuses.
    const firstRow = page.locator("table tbody tr").first();
    await expect(firstRow).toContainText(/Active|Trialing|Past due|Cancelled/);

    // Expanding a row (the toggle in its first cell) lazily loads the detail + renewal-history timeline.
    await firstRow.locator("td").first().locator("button").click();
    await expect(page.getByRole("heading", { name: /renewal history/i })).toBeVisible({ timeout: 10_000 });
  });

  // Audit E3 / ADR-0096: Renew of a period that has not ended asks the operator to confirm billing early first; a double
  // click on Renew lands on "Not now" (never on the confirm), so nothing is charged until the explicit confirm.
  test("renewing a period that has not ended needs the explicit bill-early confirm", async ({ page, request }) => {
    const login = await request.post(`${GATEWAY}/api/identity/login`, {
      data: { email: "admin@3commerce.local", password: "dev-admin-password-1" },
    });
    expect(login.ok()).toBeTruthy();
    const list = (await (await request.get(`${GATEWAY}/api/payments/admin/subscriptions/?tenantId=${TENANT_ID}`)).json()) as Sub[];
    const notDue = list.find((s) => s.status === "Active" && new Date(s.currentPeriodEnd).getTime() > Date.now() + 86_400_000);
    test.skip(!notDue, "no active subscription with a period still running");

    await loginAsAdmin(page);
    await page.goto("/subscriptions");
    const row = page.locator(`tr[data-subscription="${notDue!.id}"]`);
    await expect(row).toBeVisible({ timeout: 30_000 });
    const before = await periods(request, notDue!.id);

    // A double click arms the confirm (and then lands on Renew again or on "Not now", never on the confirm): nothing charged.
    const confirm = row.getByTestId("renew-bill-early");
    await row.getByRole("button", { name: /^renew$/i }).dblclick();
    await expect(confirm.or(row.getByRole("button", { name: /^renew$/i }))).toBeVisible();
    expect(await periods(request, notDue!.id)).toBe(before);

    // The double click's two round trips can still be re-rendering the row (armed, then "Not now"), so a one-shot
    // "is the confirm up?" read raced it and clicked a Renew that was being replaced. Arm until the confirm stays up;
    // Renew only arms, so a repeat click never charges.
    await expect(async () => {
      if (!(await confirm.isVisible())) await row.getByRole("button", { name: /^renew$/i }).click({ timeout: 2_000 });
      await expect(confirm).toBeVisible({ timeout: 2_000 });
    }).toPass({ timeout: 30_000 });
    await expect(confirm).toContainText(/bill early/i);
    expect(await periods(request, notDue!.id)).toBe(before);           // still nothing charged
    await capture(row, "subscription-renew-bill-early-confirm");

    await confirm.click();
    await expect(page.getByText("Subscription renewed.")).toBeVisible({ timeout: 15_000 });
    await expect.poll(() => periods(request, notDue!.id)).toBe(before + 1); // billed once
  });
});
