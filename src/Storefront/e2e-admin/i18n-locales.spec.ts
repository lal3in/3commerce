import { test, expect } from "../e2e-support/fixtures";
import { capture } from "../e2e-support/screenshots";
import { horizontalOverflow, resx, setPortalCulture } from "../e2e-support/resx";
import { loginAsAdmin } from "./helpers";

// Audit E19: the admin labels that used to fall back to English (Suppliers page, Orders/Ledger filters) render in the
// operator's chosen language, with no layout pushed past the viewport. ResxCompletenessTests pins the files; this pins
// that the running admin actually serves them. Expected text is read from the resx, not copied here.
const ADMIN = process.env.ADMIN_URL ?? "http://localhost:5200";
const en = resx("Admin", null);

for (const locale of ["de", "fr", "zh"]) {
  test(`previously-English admin pages render in ${locale}`, async ({ page, context }) => {
    const t = resx("Admin", locale);
    await loginAsAdmin(page); // signs in through the English form; the language is a per-session choice after that
    await setPortalCulture(context, ADMIN, locale);
    const main = page.getByRole("main");

    await page.goto("/suppliers");
    await expect(page.getByRole("heading", { name: t["Suppliers.Title"], exact: true }).first()).toBeVisible({ timeout: 30_000 });
    await expect(main.getByText(t["Suppliers.Tenant"], { exact: false }).first()).toBeVisible();
    await expect(main.getByRole("heading", { name: en["Suppliers.List"], exact: true })).toHaveCount(0);
    expect(await horizontalOverflow(page), "suppliers page overflows horizontally").toBeLessThanOrEqual(1);
    await capture(page, `suppliers-${locale}`);

    await page.goto("/orders");
    await expect(main.getByText(t["Orders.Filter.From"], { exact: true })).toBeVisible({ timeout: 30_000 });
    await expect(main.getByRole("button", { name: t["Orders.Filter.Clear"], exact: true })).toBeVisible();
    await expect(main.getByText(en["Orders.Filter.From"], { exact: true })).toHaveCount(0);
    expect(await horizontalOverflow(page), "orders page overflows horizontally").toBeLessThanOrEqual(1);
    await capture(page, `orders-filters-${locale}`);

    await page.goto("/ledger");
    await expect(main.getByText(t["Ledger.Filter.From"], { exact: true })).toBeVisible({ timeout: 30_000 });
    await expect(main.getByText(t["Ledger.Filter.Currency"], { exact: true }).first()).toBeVisible();
    await expect(main.getByText(en["Ledger.Filter.From"], { exact: true })).toHaveCount(0);
    expect(await horizontalOverflow(page), "ledger page overflows horizontally").toBeLessThanOrEqual(1);
    await capture(page, `ledger-filters-${locale}`);
  });
}
