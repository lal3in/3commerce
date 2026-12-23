import { test, expect } from "../e2e-support/fixtures";
import { loginAsAdmin } from "./helpers";

// Audit E13: every destructive admin button is two-click. The first click only arms it (the label turns into
// "Confirm?"); clicking elsewhere disarms it. Nothing is deleted here — the specs stop short of the second click, so
// they are safe on a shared seed — and the row is still listed afterwards, proving the first click did not act.
test.describe("destructive admin actions ask first", () => {
  test("Catalog: Delete arms to a confirm and disarms on focus loss; the product stays", async ({ page }) => {
    await loginAsAdmin(page);
    await page.goto("/catalog");
    await expect(page.getByRole("heading", { name: /^catalog$/i })).toBeVisible();
    await expect(page.locator("table tbody tr").first()).toBeVisible({ timeout: 30_000 });
    const rows = await page.locator("table tbody tr").count();

    const del = page.locator("table tbody tr").first().locator('button[data-armed]');
    await expect(async () => {
      await del.click();
      await expect(del).toHaveAttribute("data-armed", "true", { timeout: 2_000 });
    }).toPass({ timeout: 20_000 });
    await expect(del).toHaveText(/confirm/i);
    await page.getByRole("heading", { name: /^catalog$/i }).click();
    await del.evaluate((b) => (b as HTMLElement).blur());
    await expect(del).toHaveAttribute("data-armed", "false");
    expect(await page.locator("table tbody tr").count()).toBe(rows);
  });

  test("Xero mappings: Delete arms to a confirm", async ({ page }) => {
    await loginAsAdmin(page);
    await page.goto("/xero-mappings");
    await expect(async () => {
      await page.getByRole("button", { name: /^load$/i }).click();
      await expect(page.locator("select").first()).toBeVisible({ timeout: 2_000 });
    }).toPass({ timeout: 20_000 });
    const del = page.locator("button[data-armed]").first();
    test.skip((await del.count()) === 0, "no Xero mappings in this environment");
    await del.click();
    await expect(del).toHaveAttribute("data-armed", "true");
    await del.evaluate((b) => (b as HTMLElement).blur());
    await expect(del).toHaveAttribute("data-armed", "false");
  });

  test("Subscriptions: Cancel arms to a confirm", async ({ page }) => {
    await loginAsAdmin(page);
    await page.goto("/subscriptions");
    await expect(page.locator("table thead")).toBeVisible({ timeout: 30_000 });
    const cancel = page.locator("table tbody button[data-armed]:not([disabled])").first();
    test.skip((await cancel.count()) === 0, "no cancellable subscription in this environment");
    await cancel.click();
    await expect(cancel).toHaveAttribute("data-armed", "true");
    await cancel.evaluate((b) => (b as HTMLElement).blur());
    await expect(cancel).toHaveAttribute("data-armed", "false");
  });
});
