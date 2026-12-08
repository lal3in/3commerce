import { existsSync, readFileSync } from "node:fs";
import path from "node:path";
import { test, expect } from "./fixtures";
import { normalizeIp, resolveClientIp, signClientIp, signedClientIpHeaders } from "../lib/client-ip";

// ADR-0081 (audit F-H): the storefront's server actions call the gateway from the storefront server, so they forward
// the SHOPPER's address as a signed pair — otherwise every shopper shares the server's auth rate-limit window.

// The shared test vector: the same key/ip/time give the same signature in the .NET verifier
// (src/Gateway/tests/ClientIpSignatureTests.cs) — a drift between the two signers breaks one side.
const VECTOR_KEY = "test-client-ip-key-0123456789abcdef0123";
const VECTOR_TIME = 1700000000;

test.describe("Client IP forwarding (pure)", () => {
  test("signature matches the shared .NET test vector", () => {
    expect(signClientIp("203.0.113.7", VECTOR_KEY, VECTOR_TIME)).toBe(
      "1700000000.sgY4Aj40v8HScDqGIT6mFZ2gd-uesiCkcR9ernMYS_4",
    );
    expect(signClientIp("2001:db8::1", VECTOR_KEY, VECTOR_TIME)).toBe(
      "1700000000.4SKopkWhdWdcu1YDtKYjoRb8oThR-fd3KVM7tNNskrk",
    );
  });

  test("the client is the entry trustedHops from the right of X-Forwarded-For", () => {
    // Direct (dev/compose): Next.js put the socket peer there.
    expect(resolveClientIp("198.51.100.4", 0)).toBe("198.51.100.4");
    // One proxy (ingress) in front: it appended the peer it saw; whatever the client sent on the left is ignored.
    expect(resolveClientIp("6.6.6.6, 198.51.100.4", 1)).toBe("6.6.6.6");
    expect(resolveClientIp("6.6.6.6, 198.51.100.4, 10.0.0.9", 1)).toBe("198.51.100.4");
    // Fewer entries than hops: the leftmost is the best there is.
    expect(resolveClientIp("198.51.100.4", 2)).toBe("198.51.100.4");
    expect(resolveClientIp(null, 0)).toBeNull();
    expect(resolveClientIp("", 1)).toBeNull();
    expect(resolveClientIp("not-an-ip", 0)).toBeNull();
  });

  test("entries are normalised to a bare address", () => {
    expect(normalizeIp("::ffff:203.0.113.7")).toBe("203.0.113.7");
    expect(normalizeIp("203.0.113.7:51234")).toBe("203.0.113.7");
    expect(normalizeIp("[2001:db8::1]:443")).toBe("2001:db8::1");
    expect(normalizeIp("2001:db8::1")).toBe("2001:db8::1");
    expect(normalizeIp("unknown")).toBeNull();
  });

  test("no key or no address = no headers (the gateway keys on the storefront server)", () => {
    expect(signedClientIpHeaders(null, VECTOR_KEY, VECTOR_TIME)).toEqual({});
    expect(signedClientIpHeaders("203.0.113.7", undefined, VECTOR_TIME)).toEqual({});
    expect(signedClientIpHeaders("203.0.113.7", VECTOR_KEY, VECTOR_TIME)).toEqual({
      "X-3C-Client-Ip": "203.0.113.7",
      "X-3C-Client-Ip-Signature": "1700000000.sgY4Aj40v8HScDqGIT6mFZ2gd-uesiCkcR9ernMYS_4",
    });
  });
});

// Live: the login server action reaches the gateway as THIS browser, not as the storefront server. The bare-run gateway
// logs each auth request's resolved client at Debug (.run/gateway.log); a stack without that log (compose) skips. A
// storefront started without CLIENT_IP_SIGNING_KEY fails here — that is the regression this guards.
const GATEWAY_LOG = path.resolve(__dirname, "../../../.run/gateway.log");

test.describe("Client IP forwarding (live)", () => {
  test("the login server action forwards the shopper's address, signed", async ({ page }) => {
    test.skip(!existsSync(GATEWAY_LOG), `no bare-run gateway log at ${GATEWAY_LOG}`);
    // A distinctive documentation-range address per run. The storefront is directly exposed here (TRUSTED_PROXY_HOPS=0),
    // so the X-Forwarded-For the browser sends is what Next.js hands the server action.
    const shopper = `198.51.100.${10 + (Date.now() % 200)}`;
    await page.setExtraHTTPHeaders({ "X-Forwarded-For": shopper });

    await page.goto("/login");
    await page.getByLabel("Email").fill(`ip-forwarding-${Date.now()}@example.com`);
    await page.getByLabel("Password").fill("definitely-wrong");
    await page.getByRole("button", { name: /log in/i }).click();
    await expect(page.getByText(/invalid email or password/i)).toBeVisible();

    await expect
      .poll(() => readFileSync(GATEWAY_LOG, "utf8").includes(`route=Login client=${shopper} source=signed`), {
        timeout: 10_000,
        message: `gateway log should show the login keyed on ${shopper} (source=signed)`,
      })
      .toBe(true);
  });
});
