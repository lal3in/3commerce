import { createHmac } from "node:crypto";
import { type Page, type APIRequestContext, expect } from "@playwright/test";
import { cartLine, ensureSellableStock } from "../e2e-support/stock";

const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";
const ADMIN_EMAIL = "admin@3commerce.local";
const ADMIN_PASSWORD = "dev-admin-password-1";

/** The dashboard is interactive-only (no prerender): its heading appears once the circuit has connected and rendered,
 *  which on a loaded runner can take longer than the default expect budget. */
const DASHBOARD_READY_MS = 45_000;

/** Logs into the Blazor admin via its real form (handles the antiforgery token). Two waits, two meanings (audit E15:
 *  one login timed out under load): the sign-in itself is done when the form posts and redirects away from /login; the
 *  dashboard is ready when its interactive circuit has rendered the heading. */
export async function loginAsAdmin(page: Page): Promise<void> {
  await page.goto("/login");
  await page.getByLabel("Email").fill(ADMIN_EMAIL);
  await page.getByLabel("Password").fill(ADMIN_PASSWORD);
  await page.getByRole("button", { name: /sign in/i }).click();
  await expect(page, "sign-in did not leave /login (wrong credentials or the gateway refused it)").not.toHaveURL(/\/login(\?|$)/, {
    timeout: 30_000,
  });
  await expect(page.getByRole("heading", { name: /dashboard/i })).toBeVisible({ timeout: DASHBOARD_READY_MS });
}

/** The page's data has loaded: its interactive circuit rendered, and no "Loading…" placeholder (Common.Loading,
 *  Home.Loading "Loading metrics…", Offers.Loading …) is left in the main content. Replaces the fixed "let the Blazor
 *  circuit load" sleeps (audit E15). Pass the page's heading so a not-yet-rendered page can't pass vacuously. */
export async function adminLoaded(page: Page, heading: RegExp | string): Promise<void> {
  await expect(page.getByRole("heading", { name: heading }).first()).toBeVisible({ timeout: 30_000 });
  await expect(page.getByRole("main").getByText(/^Loading/)).toHaveCount(0, { timeout: 30_000 });
}

/** Resolve a live demo storefront (au/eu/us) — its id AND currency — so seeded orders belong to a real
 *  storefront (never the synthetic default) and we can pick a product priced in that store's currency.
 *  Returns null when none is published — callers should test.skip in that case. */
export async function demoStorefront(request: APIRequestContext): Promise<{ id: string; currency: string } | null> {
  for (const slug of ["eu", "au", "us"]) {
    const r = await request.get(`${GATEWAY}/api/catalog/storefronts/public?slug=${slug}`);
    if (r.ok()) {
      const s = (await r.json()) as { id: string; currency: string };
      return { id: s.id, currency: s.currency };
    }
  }
  return null;
}

/** Back-compat: just the id (callers that only guard with test.skip on presence). */
export async function demoStorefrontId(request: APIRequestContext): Promise<string | null> {
  return (await demoStorefront(request))?.id ?? null;
}

/**
 * Seeds a confirmed, paid order and an open RMA via the gateway API, returning the orderId.
 * Stands in for the customer journey so the admin UI test can focus on approve → refund.
 * The order is attributed to a demo storefront (every order must belong to one); callers guard with
 * demoStorefrontId(...) + test.skip when no demo store is published (import-only stack).
 */
export async function seedPaidOrder(request: APIRequestContext): Promise<{ orderId: string; gross: number }> {
  const store = await demoStorefront(request);
  expect(store, "a demo storefront must be published to attribute the order (dev-up --data full)").toBeTruthy();
  const { id: storefrontId, currency } = store!;
  // Admin session also satisfies the customer policy (cart/checkout/rma).
  const login = await request.post(`${GATEWAY}/api/identity/login`, {
    data: { email: ADMIN_EMAIL, password: ADMIN_PASSWORD },
  });
  expect(login.ok()).toBeTruthy();

  // Pick a product actually SELLABLE on this storefront: scoped to the store's PUBLISHED catalog in its
  // currency, so it passes the approval-gated availability gate (DECISION A) and has a resolvable price.
  // A bare global products[0] can be an unapproved / unpublished / 0-stock fixture (e.g. the products the
  // approval-gated-availability spec creates, which are newest and Active) — checkout rejects those with a
  // 400, leaving orderId undefined and the whole seed helper throwing.
  const products = await (
    await request.get(`${GATEWAY}/api/catalog/products?storefrontId=${storefrontId}&currency=${currency}&pageSize=1`)
  ).json();
  expect(Array.isArray(products) && products.length > 0, "the demo storefront must publish a sellable product").toBeTruthy();
  const productId = products[0].id as string;

  // In the store's currency: checkout refuses a cart in any other currency (ADR-0059).
  const added = await request.post(`${GATEWAY}/api/ordering/cart/items`, { data: { productId, quantity: 1, currency } });
  expect(added.ok(), `add to cart → ${added.status()}: ${await added.text()}`).toBeTruthy();
  // Checkout holds the warehouse stock it buys (ADR-0078): never depend on what earlier runs left (audit C6).
  await ensureSellableStock([cartLine(await added.json(), productId)]);
  // An Idempotency-Key per checkout (ADR-0074): a retry with it can never charge twice.
  const checkout = await request.post(`${GATEWAY}/api/ordering/checkout`, {
    headers: { "Idempotency-Key": crypto.randomUUID() },
    data: {
      email: "buyer@example.com",
      storefrontId,
      shippingAddress: { name: "B", line1: "1 St", city: "Berlin", postcode: "10115", country: "DE" },
    },
  });
  // A refusal is problem+json (title/detail/checkoutBlock): surface it instead of failing later on orderId.
  expect(checkout.ok(), `checkout → ${checkout.status()}: ${await checkout.text()}`).toBeTruthy();
  const order = await checkout.json();
  const orderId = order.orderId as string;
  const gross = order.grossMinor as number;

  // Let the saga start, then complete the simulated payment.
  await new Promise((r) => setTimeout(r, 3000));
  const intent = `pi_fake_${orderId.replace(/-/g, "")}`;
  await request.post(`${GATEWAY}/api/payments/dev/simulate-payment/${intent}`);

  // Wait for the order to confirm.
  await expect
    .poll(async () => (await (await request.get(`${GATEWAY}/api/ordering/orders/${orderId}/status`)).json()).status, {
      timeout: 30_000,
    })
    .toBe("Confirmed");

  return { orderId, gross };
}

export async function seedPaidOrderWithRma(request: APIRequestContext): Promise<{ orderId: string }> {
  const { orderId, gross } = await seedPaidOrder(request);

  // Customer requests an RMA for the whole order → saga in Requested. NOTE: this claims the FULL order's
  // refundable quantity, so a caller must not then expect to refund the same order again (nothing left).
  //
  // RequestRma 404s until the OrderConfirmed → OrderSnapshot projection lands in Support, which can lag
  // under full-suite load (a prior test's bulk import floods the bus). Firing once and ignoring the status
  // silently dropped the RMA, so the admin-list poll then timed out. Retry the POST until it's accepted.
  await expect
    .poll(
      async () =>
        (
          await request.post(`${GATEWAY}/api/support/rma`, {
            data: { orderId, email: "buyer@example.com", amountMinor: gross, reason: "damaged" },
          })
        ).status(),
      { timeout: 60_000 },
    )
    .toBe(202);
  // Accepted → give the RmaRequested → admin-list projection a moment to surface it.
  await expect
    .poll(async () => {
      const rmas = await (await request.get(`${GATEWAY}/api/support/admin/rmas`)).json();
      return rmas.some((r: { orderId: string }) => r.orderId === orderId);
    }, { timeout: 20_000 })
    .toBeTruthy();

  return { orderId };
}

/**
 * A `Z??` currency code that is NOT yet in the registry, for specs that add a throwaway currency.
 *
 * The registry persists across runs on a long-lived dev database (and a disabled code still exists, so it
 * can't be re-added), so a random pick from the 676 `Z??` codes eventually collided ("Currency ZLO already
 * exists."). Instead read every code the /currencies page lists — it shows disabled ones too
 * (`includeDisabled=true`) — and return the first unused code in a fixed order, so the pick is deterministic
 * (a fresh CI DB always gets the first code of the range). `secondLetters` partitions the space per spec, so
 * two specs never race for the same code even when run in parallel. Fails clearly once a range is used up.
 *
 * Call it on the /currencies page after the Blazor circuit has rendered the list.
 */
export async function unusedCurrencyCode(page: Page, secondLetters: string): Promise<string> {
  const table = page.locator("table").first();
  // The seeded registry always has AUD: once it renders, the whole list has rendered (one batch).
  await expect(table.getByText("AUD", { exact: true }).first()).toBeVisible({ timeout: 10_000 });
  const existing = new Set(
    (await table.locator("tbody tr td:first-child code").allInnerTexts()).map((c) => c.trim().toUpperCase()),
  );
  const letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
  for (const second of secondLetters) {
    for (const third of letters) {
      const code = `Z${second}${third}`;
      if (!existing.has(code)) return code;
    }
  }
  throw new Error(
    `Every throwaway currency code Z[${secondLetters}]? is already in the registry (${existing.size} codes listed) — ` +
      "currencies can't be deleted, so reset the dev database (scripts/dev-up.sh --fresh).",
  );
}

export async function rmaState(request: APIRequestContext, orderId: string): Promise<string | undefined> {
  const rmas = await (await request.get(`${GATEWAY}/api/support/admin/rmas`)).json();
  return rmas.find((r: { orderId: string }) => r.orderId === orderId)?.state;
}

/**
 * RFC 6238 TOTP (HMAC-SHA1, 30 s, 6 digits) — what an authenticator app shows for a Base32 secret at `at` (ms).
 * The step-up E2E (ADR-0085) enrols a throwaway admin and answers its prompts with these codes. Identity accepts the
 * current step ±1 and each step only once, so callers pick a step newer than the last one used.
 */
export function totp(secretBase32: string, at: number = Date.now()): string {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = 0;
  let value = 0;
  const bytes: number[] = [];
  for (const c of secretBase32.replace(/=+$/, "").toUpperCase()) {
    value = (value << 5) | alphabet.indexOf(c);
    bits += 5;
    if (bits >= 8) {
      bits -= 8;
      bytes.push((value >>> bits) & 0xff);
    }
  }
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(at / 1000 / 30)));
  const hash = createHmac("sha1", Buffer.from(bytes)).update(counter).digest();
  const offset = hash[19] & 0x0f;
  const binary =
    ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
  return (binary % 1_000_000).toString().padStart(6, "0");
}
