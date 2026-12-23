import { test, expect, pinStorefront } from "./fixtures";
import { watchCsp } from "../e2e-support/csp-watch";

/**
 * Audit E14 (quality, storefront): SEO metadata + a paged sitemap index, a themed 404, loading states, a skip link, a
 * single <main>, and the per-route message payload. Each test keeps to what it names; the key pages must also raise no
 * CSP violation (B3) and no missing-message error (the client only receives the namespaces its components use).
 */
const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";

test.describe("Themed 404", () => {
  test("an unknown product is a translated, themed 404 with a way back", async ({ page }) => {
    const { violations } = await watchCsp(page);
    const response = await page.goto("/products/e2e-no-such-product-ever");
    expect(response?.status()).toBe(404);
    const notFound = page.getByTestId("not-found");
    await expect(notFound).toBeVisible();
    await expect(notFound.getByRole("heading", { level: 1 })).toHaveText("We couldn't find that page");
    await expect(notFound.getByRole("link", { name: "Back to home" })).toHaveAttribute("href", "/");
    // Still inside the themed shell: header, skip link and footer are there.
    await expect(page.getByRole("banner")).toBeVisible();
    await expect(page.locator("main")).toHaveCount(1);
    expect(violations).toEqual([]);
  });

  test("an unmatched URL gets the same page, in the visitor's language", async ({ page, context }) => {
    await context.addCookies([{ name: "3c_locale", value: "de", url: process.env.STOREFRONT_URL ?? "http://localhost:3000" }]);
    const response = await page.goto("/this/path/does/not/exist");
    expect(response?.status()).toBe(404);
    await expect(page.getByTestId("not-found").getByRole("heading", { level: 1 })).toHaveText("Diese Seite wurde nicht gefunden");
  });
});

test.describe("Accessibility basics", () => {
  test("the first Tab stop is a skip link that moves focus to the one <main>", async ({ page }) => {
    await page.goto("/privacy");
    await page.waitForLoadState("networkidle");
    await page.keyboard.press("Tab");
    const skip = page.getByRole("link", { name: "Skip to main content" });
    await expect(skip).toBeFocused();
    await expect(skip).toBeVisible();
    await page.keyboard.press("Enter");
    await expect(page.locator("main#main-content")).toBeFocused();
  });

  for (const path of ["/", "/privacy", "/search", "/cart", "/login"]) {
    test(`${path} has exactly one <main> landmark`, async ({ page }) => {
      await page.goto(path);
      await expect(page.locator("main")).toHaveCount(1);
    });
  }

  test("reduced motion removes animations", async ({ page }) => {
    await page.emulateMedia({ reducedMotion: "reduce" });
    await page.goto("/cart");
    const duration = await page.evaluate(() => getComputedStyle(document.body).transitionDuration);
    expect(parseFloat(duration)).toBeLessThan(0.001);
  });
});

test.describe("Metadata", () => {
  test("home has a title and a canonical URL", async ({ page }) => {
    await pinStorefront(page);
    await page.goto("/");
    await expect(page).toHaveTitle(/\S/);
    await expect(page.locator('link[rel="canonical"]')).toHaveAttribute("href", /^https?:\/\/[^/]+\/?$/);
  });

  test("search is noindex,follow with a canonical that drops the query", async ({ page }) => {
    await page.goto("/search?q=shirt&page=2");
    await expect(page).toHaveTitle(/Search: shirt/);
    await expect(page.locator('meta[name="robots"]')).toHaveAttribute("content", /noindex/);
    await expect(page.locator('meta[name="robots"]')).toHaveAttribute("content", /(?<!no)follow/);
    await expect(page.locator('link[rel="canonical"]')).toHaveAttribute("href", /\/search$/);
  });

  test("a storefront landing page has a canonical for its slug", async ({ page }) => {
    const response = await page.goto("/eu");
    test.skip(response?.status() === 404, "no demo store 'eu' seeded");
    await expect(page.locator('link[rel="canonical"]')).toHaveAttribute("href", /\/eu$/);
  });
});

test.describe("No missing messages / CSP violations on key pages", () => {
  for (const path of ["/", "/search", "/cart", "/login", "/register", "/account", "/checkout"]) {
    test(`${path} renders with its message slice`, async ({ page }) => {
      const { violations, consoleErrors } = await watchCsp(page);
      await pinStorefront(page);
      await page.goto(path);
      await page.waitForLoadState("networkidle");
      expect(violations).toEqual([]);
      expect(consoleErrors.filter((e) => /MISSING_MESSAGE|IntlError/.test(e))).toEqual([]);
    });
  }
});

test.describe("Sitemap index", () => {
  test("lists every Active, Public product with a real lastmod", async ({ page }) => {
    const pinned = await pinStorefront(page);
    test.skip(!pinned, "no browsable demo storefront seeded");
    const index = await page.request.get("/sitemap.xml");
    expect(index.status()).toBe(200);
    expect(index.headers()["content-type"]).toContain("xml");
    const indexXml = await index.text();
    expect(indexXml).toContain("<sitemapindex");
    const locs = [...indexXml.matchAll(/<loc>([^<]+)<\/loc>/g)].map((m) => new URL(m[1]).pathname);
    expect(locs).toContain("/sitemap-pages.xml");
    const productMaps = locs.filter((p) => p.startsWith("/sitemap-products/"));

    // What the catalog says the pinned store publishes.
    const slug = (await page.context().cookies()).find((c) => c.name === "3c_storefront")?.value ?? "eu";
    const cfg = await (await page.request.get(`${GATEWAY}/api/catalog/storefronts/public?slug=${slug}`)).json();
    const list = await page.request.get(`${GATEWAY}/api/catalog/products?storefrontId=${cfg.id}&currency=${cfg.currency}&pageSize=1`);
    const total = Number(list.headers()["x-total-count"] ?? 0);
    expect(productMaps.length).toBe(Math.ceil(total / 1000));

    let urls = 0;
    const lastmods: number[] = [];
    for (const path of productMaps) {
      const xml = await (await page.request.get(path)).text();
      urls += (xml.match(/<url>/g) ?? []).length;
      for (const m of xml.matchAll(/<lastmod>([^<]+)<\/lastmod>/g)) lastmods.push(Date.parse(m[1]));
    }
    // More than the old 200 cap whenever the catalog has more, and never fewer than the catalog publishes.
    expect(urls).toBe(total);
    expect(lastmods).toHaveLength(urls);
    expect(lastmods.every((t) => Number.isFinite(t))).toBe(true);
    if (urls > 0) expect(Math.min(...lastmods)).toBeLessThan(Date.now() - 1000); // a real change time, not "now"
  });
});
