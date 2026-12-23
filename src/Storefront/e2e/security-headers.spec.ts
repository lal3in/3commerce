import { test, expect, pinStorefront } from "./fixtures";
import { scriptSrc, watchCsp } from "../e2e-support/csp-watch";

/**
 * Audit B3 / F-G (ADR-0082): the storefront's browser security policy.
 *  - every response carries nosniff, Referrer-Policy, X-Frame-Options DENY, Permissions-Policy; every page a nonce CSP
 *    (frame-ancestors 'none', no 'unsafe-inline' script), HSTS only from a production build reached over https;
 *  - the session (and every other) cookie is Secure in a production build — the mode e2e-verify / CI run;
 *  - the key journeys (home, product, cart, checkout with the payment step, account) raise NO CSP violation.
 * Production vs `next dev` is read off the policy itself: only `next dev` allows 'unsafe-eval'.
 */
const STOREFRONT = process.env.STOREFRONT_URL ?? "http://localhost:3000";

async function pagePolicy(request: import("@playwright/test").APIRequestContext, path = "/") {
  const response = await request.get(path);
  const csp = response.headers()["content-security-policy"] ?? "";
  return { response, csp, production: !scriptSrc(csp).includes("'unsafe-eval'") };
}

test.describe("Storefront security headers", () => {
  test("a page carries the baseline headers and a nonce CSP that matches its scripts", async ({ request }) => {
    const { response, csp } = await pagePolicy(request, "/privacy");
    const headers = response.headers();
    expect(headers["x-content-type-options"]).toBe("nosniff");
    expect(headers["referrer-policy"]).toBe("strict-origin-when-cross-origin");
    expect(headers["x-frame-options"]).toBe("DENY");
    expect(headers["permissions-policy"]).toContain("camera=()");
    expect(headers["x-powered-by"]).toBeUndefined();
    // Plain http: never HSTS (a browser ignores it anyway; dev must not cache one for localhost).
    expect(headers["strict-transport-security"]).toBeUndefined();

    expect(csp).toContain("frame-ancestors 'none'");
    expect(csp).toContain("object-src 'none'");
    expect(csp).toContain("base-uri 'self'");
    const scripts = scriptSrc(csp);
    expect(scripts).toContain("'strict-dynamic'");
    expect(scripts).not.toContain("'unsafe-inline'");
    const nonce = /'nonce-([^']+)'/.exec(scripts)?.[1];
    expect(nonce, "script-src carries a nonce").toBeTruthy();

    // Every executable <script> Next rendered carries THIS response's nonce (JSON-LD data blocks need none).
    const html = await response.text();
    const tags = html.match(/<script\b[^>]*>/g) ?? [];
    const executable = tags.filter((t) => !/type="application\/ld\+json"/.test(t));
    expect(executable.length).toBeGreaterThan(0);
    for (const tag of executable) expect(tag, tag).toContain(`nonce="${nonce}"`);

    // A fresh nonce per response.
    const again = await pagePolicy(request, "/privacy");
    expect(/'nonce-([^']+)'/.exec(again.csp)?.[1]).not.toBe(nonce);
  });

  test("API routes carry the baseline headers too", async ({ request }) => {
    const response = await request.get("/api/order-status/00000000-0000-0000-0000-000000000000");
    expect(response.headers()["x-content-type-options"]).toBe("nosniff");
    expect(response.headers()["x-frame-options"]).toBe("DENY");
    expect(response.headers()["referrer-policy"]).toBe("strict-origin-when-cross-origin");
  });

  test("HSTS comes only from a production build reached over https", async ({ request }) => {
    const { production } = await pagePolicy(request);
    const viaTls = await request.get("/privacy", { headers: { "x-forwarded-proto": "https" } });
    const hsts = viaTls.headers()["strict-transport-security"];
    if (production) {
      expect(hsts).toBe("max-age=31536000; includeSubDomains");
      expect(viaTls.headers()["content-security-policy"]).toContain("upgrade-insecure-requests");
    } else {
      expect(hsts).toBeUndefined();
    }
  });

  test("another site cannot frame the storefront", async ({ page }) => {
    await page.setContent(`<iframe id="sf" src="${STOREFRONT}/privacy" width="600" height="400"></iframe>`);
    await page.waitForTimeout(3_000); // e2e-sleep-ok: an observation window — the refused frame must NOT render in it
    const child = page.frames().find((f) => f !== page.mainFrame());
    const rendered = await child
      ?.evaluate(() => document.querySelector("header") !== null && location.href.startsWith("http"))
      .catch(() => false);
    expect(rendered ?? false).toBe(false);
  });
});

test.describe("Storefront CSP in the browser", () => {
  test("home, product, cart, checkout and account raise no CSP violation; the session cookie is Secure in production", async ({
    page,
    context,
    request,
  }) => {
    test.setTimeout(180_000);
    const { production } = await pagePolicy(request);
    const watch = await watchCsp(page);

    // As a guest: home → product → cart → checkout (shipping rates, payment step) → confirmation (mock payment).
    const pinned = await pinStorefront(page);
    if (pinned) {
      const pin = (await context.cookies()).find((c) => c.name === "3c_storefront");
      expect(pin?.secure).toBe(production);

      const product = page.locator('a[href*="physical-warehouse"]').first();
      await ((await product.count()) > 0 ? product : page.locator('a[href^="/products/"]').first()).click();
      await expect(page.getByRole("button", { name: /add to cart/i })).toBeVisible();
      await page.getByRole("button", { name: /add to cart/i }).click();
      await expect(page).toHaveURL(/\/cart/);
      const cart = (await context.cookies()).find((c) => c.name === "3c_cart");
      if (cart) expect(cart.secure).toBe(production);

      await page.getByRole("link", { name: /checkout/i }).click();
      await expect(page).toHaveURL(/\/checkout/);
      await page.getByLabel("Email").fill(`e2e-csp-guest-${Date.now()}@example.com`);
      const shipping = page.locator("section").filter({ has: page.getByRole("heading", { name: "Shipping address" }) });
      if ((await shipping.count()) > 0) {
        await shipping.getByLabel("Full name").fill("Test Shopper");
        await shipping.getByLabel("Address").fill("1 Test Street");
        await shipping.getByLabel("City").fill("Berlin");
        await shipping.getByLabel("Postcode").fill("10115");
        await shipping.getByLabel(/country/i).selectOption("DE");
        const rates = page.getByRole("button", { name: /get shipping rates/i });
        if ((await rates.count()) > 0) {
          await rates.click();
          await expect(page.locator('input[name="selectedShippingQuoteId"]')).toHaveCount(1);
        }
      }
      const place = page.getByRole("button", { name: /authorize & place order/i });
      await expect(place).toBeVisible();
      await place.click();
      await expect(page).toHaveURL(/\/checkout\/confirmation/, { timeout: 30_000 });
      const pay = page.getByRole("button", { name: /complete test payment/i });
      if ((await pay.count()) > 0) {
        await pay.click();
        await expect(page.getByRole("heading", { name: /thank you/i })).toBeVisible({ timeout: 25_000 });
      }
    } else {
      // Import-only stack: still cover the unpinned home, search and the empty cart.
      for (const path of ["/", "/search", "/cart"]) await page.goto(path);
    }

    // Then the account: register → log in (a server action re-sets 3c_session — the cookie the browser actually holds).
    const email = `e2e-csp-${Date.now()}@example.com`;
    const password = "a-strong-password";
    await page.goto("/register");
    await page.getByLabel("Email", { exact: true }).fill(email);
    await page.getByLabel(/password/i).fill(password);
    await page.getByLabel(/first name/i).fill("Ada");
    await page.getByLabel(/last name/i).fill("Lovelace");
    await page.getByLabel(/^phone/i).fill("+61400111222");
    await page.getByLabel(/date of birth/i).fill("1990-05-01");
    await page.getByRole("button", { name: /create account/i }).click();
    await expect(page).toHaveURL(/\/login/);
    await page.getByLabel("Email", { exact: true }).fill(email);
    await page.getByLabel("Password", { exact: true }).fill(password);
    await page.getByRole("button", { name: /log in/i }).click();
    await expect(page).toHaveURL(/\/account/);
    await expect(page.getByRole("button", { name: /log out/i })).toBeVisible();

    const session = (await context.cookies()).find((c) => c.name === "3c_session");
    expect(session, "3c_session is set after login").toBeTruthy();
    expect(session!.httpOnly).toBe(true);
    expect(session!.sameSite).toBe("Lax");
    expect(session!.secure, `3c_session Secure in a ${production ? "production" : "dev"} build`).toBe(production);

    await page.goto("/account");
    await expect(page.getByRole("button", { name: /log out/i })).toBeVisible();

    // Let late RUM batches / polling settle, then nothing may have been refused.
    await page.waitForTimeout(1_500); // e2e-sleep-ok: an observation window — asserting NO CSP violation arrives late
    if (watch.consoleErrors.length) test.info().annotations.push({ type: "console-errors", description: watch.consoleErrors.join("\n") });
    expect(watch.violations, JSON.stringify(watch.violations, null, 2)).toEqual([]);
  });
});
