import { test, expect } from "../e2e-support/fixtures";
import { scriptSrc, watchCsp } from "../e2e-support/csp-watch";
import { loginAsAdmin } from "./helpers";

/**
 * Audit B3 / F-G (ADR-0082): the Blazor admin's browser policy. Baseline headers on every response, a CSP with no inline
 * script (the image-fallback onerror runs by hash), the SignalR circuit allowed back to its own origin — and the
 * console's interactive pages (circuit, enhanced navigation, image fallbacks, live tiles) raise no CSP violation.
 */
test.describe("Admin security headers", () => {
  test("the sign-in page carries the baseline headers and a no-inline-script CSP", async ({ request }) => {
    const response = await request.get("/login");
    const headers = response.headers();
    expect(headers["x-content-type-options"]).toBe("nosniff");
    expect(headers["referrer-policy"]).toBe("strict-origin-when-cross-origin");
    expect(headers["x-frame-options"]).toBe("DENY");
    expect(headers["permissions-policy"]).toContain("camera=()");
    const csp = headers["content-security-policy"] ?? "";
    expect(csp).toContain("frame-ancestors 'none'");
    expect(csp).toContain("object-src 'none'");
    expect(csp).toMatch(/connect-src 'self' wss?:\/\//);
    expect(scriptSrc(csp)).not.toContain("'unsafe-inline'");
    expect(scriptSrc(csp)).not.toContain("'unsafe-eval'");
  });

  test("signing in and working the console raises no CSP violation", async ({ page, context }) => {
    test.setTimeout(120_000);
    const watch = await watchCsp(page);

    await loginAsAdmin(page);
    // The sign-in ticket: HttpOnly, SameSite Lax (Secure outside Development — pinned by SecurityHeadersTests).
    const ticket = (await context.cookies()).find((c) => c.name.startsWith(".AspNetCore.Cookies"));
    expect(ticket?.httpOnly).toBe(true);
    expect(ticket?.sameSite).toBe("Lax");

    for (const [href, heading] of [
      ["/catalog", /catalog/i],
      ["/orders", /orders/i],
      ["/ledger", /ledger/i],
      ["/mission-control", /mission control/i],
    ] as const) {
      const response = await page.goto(href);
      // The FULL policy on the interactive pages too — not Blazor's own `frame-ancestors 'self'`-only header.
      const csp = response?.headers()["content-security-policy"] ?? "";
      expect(csp, href).toContain("script-src 'self'");
      expect(csp, href).toContain("frame-ancestors 'none'");
      await expect(page.getByRole("heading", { name: heading }).first()).toBeVisible();
    }
    // An interactive round-trip over the circuit (enhanced navigation through the nav links).
    await page.goto("/");
    await expect(page.getByRole("heading", { name: /dashboard/i })).toBeVisible();

    await page.waitForTimeout(1_500); // e2e-sleep-ok: an observation window — asserting NO CSP violation arrives late
    if (watch.consoleErrors.length) test.info().annotations.push({ type: "console-errors", description: watch.consoleErrors.join("\n") });
    expect(watch.violations, JSON.stringify(watch.violations, null, 2)).toEqual([]);
  });
});
