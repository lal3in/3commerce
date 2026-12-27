import { test, expect } from "../e2e-support/fixtures";
import { adminLoaded, loginAsAdmin } from "./helpers";

// The admin Orders page has a Storefront column (between Order and Status) and a top filter bar
// (start/end date, storefront, status) applied server-side. Uses the seeded demo orders.
test("Orders: Storefront column between Order and Status, and filters narrow the list", async ({ page }) => {
  await loginAsAdmin(page);
  await page.goto("/orders");
  await adminLoaded(page, /orders/i);

  const table = page.locator("table").filter({ has: page.getByRole("columnheader", { name: /placed/i }) });
  await expect(table).toBeVisible();

  // The Storefront header sits between Order and Status.
  const headers = (await table.locator("thead th").allInnerTexts()).map((h) => h.trim());
  expect(headers).toContain("Storefront");
  expect(headers.indexOf("Order")).toBeLessThan(headers.indexOf("Storefront"));
  expect(headers.indexOf("Storefront")).toBeLessThan(headers.indexOf("Status"));

  // Store-scoped orders show their storefront name.
  await expect(table.getByRole("cell", { name: /Demo .* Store/ }).first()).toBeVisible({ timeout: 10_000 });

  const main = page.getByRole("main");
  const rowsBefore = await table.locator("tbody tr").count();

  // Filter by status = Cancelled → fewer rows, and no Confirmed rows remain in the Status column.
  const statusSelect = page.locator("select").filter({ has: page.locator('option[value="Cancelled"]') });
  await statusSelect.selectOption("Cancelled");
  await main.getByRole("button", { name: "Apply", exact: true }).click();
  // Apply re-queries over the Blazor circuit (no browser request to wait on): wait until every visible Status cell
  // reads Cancelled — the filtered list — instead of sleeping (audit E15). The seed has at least one cancelled order.
  await expect
    .poll(async () => {
      const statusCells = await table.locator("tbody tr td:nth-child(3)").allInnerTexts();
      return statusCells.length > 0 && statusCells.every((s) => /Cancelled/.test(s));
    }, { timeout: 15_000 })
    .toBe(true);
  expect(await table.locator("tbody tr").count()).toBeLessThanOrEqual(rowsBefore);

  // Clear restores the unfiltered list.
  await main.getByRole("button", { name: "Clear", exact: true }).click();
  await expect(table.locator("tbody tr")).toHaveCount(rowsBefore, { timeout: 15_000 });
});

// The Orders filter bar can filter by product — a title substring (or an exact product-id GUID). Matches
// orders that contain a line for the product; the endpoint does an EXISTS over the order's lines.
test("Orders: filter by product title narrows the list to matching orders", async ({ page, request }) => {
  // Find a real product title from the catalog to search for (any word from a product's title).
  const products = (await (await request.get(
    `${process.env.GATEWAY_URL ?? "http://localhost:8080"}/api/catalog/products?pageSize=5`)).json()) as Array<{ title: string }>;
  const word = products.map((p) => p.title.split(/\s+/).find((w) => w.length >= 4)).find(Boolean);
  test.skip(!word, "no catalog product word available");

  await loginAsAdmin(page);
  await page.goto("/orders");
  await adminLoaded(page, /orders/i);
  const table = page.locator("table").filter({ has: page.getByRole("columnheader", { name: /placed/i }) });
  const main = page.getByRole("main");

  await page.getByPlaceholder("Product ID or title").fill(word!);
  await main.getByRole("button", { name: "Apply", exact: true }).click();
  await expect(main.getByRole("button", { name: "Apply", exact: true })).toBeEnabled(); // disabled while it loads

  // A nonsense product term yields zero orders (proves the filter actually constrains, not a no-op).
  await page.getByPlaceholder("Product ID or title").fill("zzz-no-such-product-xyz");
  await main.getByRole("button", { name: "Apply", exact: true }).click();
  await expect(table.locator("tbody tr")).toHaveCount(0); // retries until the re-query has rendered
});
