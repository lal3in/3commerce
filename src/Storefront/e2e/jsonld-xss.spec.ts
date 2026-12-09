import { test, expect, type APIRequestContext } from "../e2e-support/fixtures";
import { safeJsonLd } from "../lib/json-ld";

/**
 * Audit F-K: product data (admins + third-party importers) is embedded in <script type="application/ld+json">.
 * `JSON.stringify` leaves `<` alone, so a title with `</script><script>…` would execute on the product page.
 * Part 1 pins safeJsonLd as a pure function; part 2 renders a hostile product through the real stack.
 */
const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";
const HOSTILE = "</script><script>window.__xss=1</script>";

test.describe("safeJsonLd", () => {
  test("a hostile title stays data: no </script>, round-trips to the same object", () => {
    const obj = { name: HOSTILE, description: "a & b <b> \u2028 \u2029", nested: [{ brand: "</SCRIPT><!--" }] };
    const text = safeJsonLd(obj);
    expect(text).not.toMatch(/<\/script/i);
    expect(text).not.toContain("<");
    expect(text).not.toContain(">");
    expect(text).not.toContain("&");
    expect(text).not.toContain("\u2028");
    expect(text).not.toContain("\u2029");
    expect(JSON.parse(text)).toEqual(obj);
  });
});

test.describe("JSON-LD on a product page", () => {
  test("a title containing </script><script> renders as data and never executes", async ({ page, request }) => {
    const login = await request.post(`${GATEWAY}/api/identity/login`, {
      data: { email: "admin@3commerce.local", password: "dev-admin-password-1" },
    });
    test.skip(!login.ok(), "admin login unavailable (needs a booted stack)");
    const categoryId = await firstCategoryId(request);
    test.skip(categoryId === null, "no catalog category seeded");

    const slug = `e2e-xss-${Date.now()}`;
    const created = await request.post(`${GATEWAY}/api/catalog/admin/products`, {
      data: {
        slug,
        title: HOSTILE,
        description: HOSTILE,
        brand: "E2E",
        categoryId,
        variants: [{ sku: `${slug}-v1`, priceMinor: 1999, currency: "EUR", stockQuantity: 5 }],
      },
    });
    expect(created.status()).toBe(201);
    const id = ((await created.json()) as { id: string }).id;
    try {
      const response = await page.goto(`/products/${slug}`);
      test.skip(response?.status() === 404, "product not publicly visible on the default storefront (needs a published store)");
      const ld = await page.locator('script[type="application/ld+json"]').allTextContents();
      expect(ld.length).toBeGreaterThan(0);
      const product = ld.map((t) => JSON.parse(t)).find((j: unknown) => Array.isArray(j))?.[0] as { name: string };
      expect(product.name).toBe(HOSTILE);
      expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss)).toBeUndefined();
    } finally {
      await request.delete(`${GATEWAY}/api/catalog/admin/products/${id}`);
    }
  });
});

async function firstCategoryId(request: APIRequestContext): Promise<string | null> {
  const res = await request.get(`${GATEWAY}/api/catalog/categories`);
  if (!res.ok()) return null;
  const cats = (await res.json()) as Array<{ id: string }>;
  return cats.length > 0 ? cats[0].id : null;
}
