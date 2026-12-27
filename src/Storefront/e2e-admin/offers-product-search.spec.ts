import { test, expect } from "../e2e-support/fixtures";
import { loginAsAdmin } from "./helpers";
import { capture } from "../e2e-support/screenshots";

const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";

// The Offers & pricing product filter searches by product ID OR title. Typing free text (a title
// substring) used to 400 at minimal-API model binding (the param was typed Guid?); it now resolves
// matching product ids and filters the offer list — no error banner. A full product GUID still filters
// to that one product, and clearing the box shows every offer again.
test("Offers: product filter searches by title or id without 400ing", async ({ page }) => {
  await loginAsAdmin(page);
  await page.goto("/offers");
  await expect(page.getByRole("heading", { name: /offers/i }).first()).toBeVisible();
  const table = page.locator("table").first();
  await expect(table).toBeVisible({ timeout: 30_000 }); // the offers list loaded (rendered only then)
  const errorBanner = page.getByText(/does not indicate success|Bad Request|400/i);
  const productFilter = page.locator('input[title*="product" i]').first();
  const rows = table.locator("tbody tr");
  // Load re-queries over the Blazor circuit (no browser request to wait on), so each step waits for the table to show
  // the filter's result instead of sleeping (audit E15).
  const load = async (filter: string) => {
    await productFilter.fill(filter);
    await page.getByRole("button", { name: /^load$/i }).click();
  };
  const cells = (column: number) => rows.locator(`td:nth-child(${column})`).allInnerTexts();

  // The field is relabelled to make clear it accepts an id OR a title.
  await expect(page.getByText("Product (ID or title)")).toBeVisible();

  const totalRows = await rows.count();
  expect(totalRows).toBeGreaterThan(0);

  // 1) Title substring: the seed's products are titled "E2E Scenario ...". Typing "e2e" must return
  //    matching offer rows with NO 400 banner (the bug: this used to fail model binding). Every returned offer's
  //    product title (2nd column) contains the term.
  await load("e2e");
  await expect
    .poll(async () => {
      const titles = await cells(2);
      return titles.length > 0 && titles.every((t) => t.toLowerCase().includes("e2e"));
    }, { timeout: 15_000 })
    .toBe(true);
  await expect(errorBanner).toHaveCount(0);

  // A nonsense term returns zero rows (proves the filter constrains, and still no 400).
  await load("zzz-no-such-product-xyz");
  await expect(rows).toHaveCount(0);
  await expect(errorBanner).toHaveCount(0);

  // 2) A full product GUID still filters to that one product. Derive a real product id that has offers:
  //    take the first "e2e" offer row's product short-id (8 chars) and resolve the full GUID from the API.
  await load("e2e");
  await expect.poll(async () => (await cells(2)).length, { timeout: 15_000 }).toBeGreaterThan(0);
  const shortId = (await rows.first().locator("td").first().innerText()).trim();
  const products = (await (await page.request.get(
    `${GATEWAY}/api/catalog/products?pageSize=200`)).json()) as Array<{ id: string }>;
  const fullId = products.find((p) => p.id.startsWith(shortId))?.id;
  expect(fullId, "resolve a full product GUID for the first offer row").toBeTruthy();

  // Every row belongs to that product (first column shows the product's 8-char short id).
  await load(fullId!);
  await expect
    .poll(async () => {
      const shortIds = (await cells(1)).map((c) => c.trim());
      return shortIds.length > 0 && shortIds.every((c) => c === shortId);
    }, { timeout: 15_000 })
    .toBe(true);
  await expect(errorBanner).toHaveCount(0);

  await capture(page, "after-offers-guid-filter");

  // 3) Clearing the filter shows every offer again (back to the full list).
  await load("");
  await expect(rows).toHaveCount(totalRows, { timeout: 15_000 });
  await expect(errorBanner).toHaveCount(0);
});
