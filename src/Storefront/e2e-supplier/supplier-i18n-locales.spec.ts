import { test, expect, type Page } from "../e2e-support/fixtures";
import { capture } from "../e2e-support/screenshots";
import { horizontalOverflow, resx, setPortalCulture } from "../e2e-support/resx";

// Audit E19: the supplier-portal pages whose labels used to fall back to English (My details, Warehouse, Orders) render
// in the supplier's chosen language — and every shipped locale is selectable (Localization:SupportedCultures listed
// only en + fr before). A fresh Draft supplier + login is provisioned per run, as in supplier-warehouse.spec.ts.
const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";
const SUPPLIER = process.env.SUPPLIER_URL ?? "http://localhost:5300";
const TENANT = "00000000-0000-0000-0000-000000000001";
const ADMIN_EMAIL = "admin@3commerce.local";
const ADMIN_PASSWORD = "dev-admin-password-1";
const LOCALES = ["de", "es", "yue"];

const run = Date.now();
const supplier = { email: `pw.i18n.${run}@example.test`, password: "Pw-i18n-123456", entityId: "" };
const en = resx("SupplierPortal", null);

async function supplierSignIn(page: Page) {
  await page.goto("/login");
  await page.getByLabel("Email").fill(supplier.email);
  await page.getByLabel("Password").fill(supplier.password);
  await page.getByRole("button", { name: /sign in/i }).click();
  await expect(page.getByRole("heading", { name: /supplier overview/i })).toBeVisible();
}

test.describe("Supplier portal — translated pages", () => {
  test.beforeAll(async ({ playwright }) => {
    const api = await playwright.request.newContext();
    await api.post(`${GATEWAY}/api/identity/login`, { data: { email: ADMIN_EMAIL, password: ADMIN_PASSWORD } });
    await api.post(`${GATEWAY}/api/identity/register`, { data: { email: supplier.email, password: supplier.password } });
    const entity = await (await api.post(`${GATEWAY}/api/entity/entities`, {
      data: { tenantId: TENANT, type: 2, legalName: `PW i18n Supplier ${run}` },
    })).json();
    supplier.entityId = entity.id;
    await api.post(`${GATEWAY}/api/entity/entities/${supplier.entityId}/suppliers`);
    const users = await (await api.get(`${GATEWAY}/api/identity/admin/users?tenantId=${TENANT}`)).json();
    const userId = users.find((u: { email: string }) => u.email.toLowerCase() === supplier.email.toLowerCase()).id;
    await api.post(`${GATEWAY}/api/identity/admin/users/${userId}/make-supplier?tenantId=${TENANT}`, {
      data: { supplierEntityId: supplier.entityId },
    });
    await api.dispose();
  });

  test("the language switcher offers every shipped locale", async ({ page }) => {
    await page.goto("/login");
    const options = page.locator("select option");
    for (const culture of ["en", "de", "es", "fr", "yue", "zh"]) {
      await expect(options.and(page.locator(`[value="${culture}"]`))).toHaveCount(1);
    }
  });

  for (const locale of LOCALES) {
    test(`My details, Warehouse and Orders render in ${locale}`, async ({ page, context }) => {
      const t = resx("SupplierPortal", locale);
      await supplierSignIn(page); // English form; the language is a per-session choice after that
      await setPortalCulture(context, SUPPLIER, locale);

      await page.goto("/details");
      await expect(page.getByRole("heading", { name: t["Details_Title"], exact: true })).toBeVisible({ timeout: 30_000 });
      await expect(page.getByRole("heading", { name: t["Details_Identifiers"], exact: true })).toBeVisible({ timeout: 30_000 });
      await expect(page.getByRole("heading", { name: en["Details_Identifiers"], exact: true })).toHaveCount(0);
      await expect(page.getByRole("link", { name: t["Nav_Warehouse"], exact: true })).toBeVisible();
      expect(await horizontalOverflow(page), "details page overflows horizontally").toBeLessThanOrEqual(1);
      await capture(page, `details-${locale}`);

      await page.goto("/warehouse");
      await expect(page.getByRole("heading", { name: t["Warehouse_Title"], exact: true })).toBeVisible({ timeout: 30_000 });
      await expect(page.getByText(t["Warehouse_Line1"], { exact: true }).first()).toBeVisible({ timeout: 30_000 });
      await expect(page.getByText(en["Warehouse_Line1"], { exact: true })).toHaveCount(0);
      expect(await horizontalOverflow(page), "warehouse page overflows horizontally").toBeLessThanOrEqual(1);
      await capture(page, `warehouse-${locale}`);

      await page.goto("/orders");
      await expect(page.getByRole("heading", { name: t["Orders_Title"], exact: true })).toBeVisible({ timeout: 30_000 });
      await expect(page.getByText(t["Orders_Intro"], { exact: true })).toBeVisible();
      expect(await horizontalOverflow(page), "orders page overflows horizontally").toBeLessThanOrEqual(1);
      await capture(page, `orders-${locale}`);
    });
  }
});
