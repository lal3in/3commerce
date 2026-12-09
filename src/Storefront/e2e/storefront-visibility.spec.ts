import { test, expect, type APIRequestContext } from "../e2e-support/fixtures";
import { capture } from "../e2e-support/screenshots";

/**
 * ADR-0083 (audit B4, security F-M, plan D5): hidden stores stay hidden. Each test makes its own store through the admin
 * API and takes it live like an operator would (domain, payment account, activate):
 *  - a Password store shows only its password page; a wrong password is refused; the right one sets an HttpOnly
 *    per-store access cookie and opens the store (rendered noindex);
 *  - a Private store is a 404, exactly like an unknown slug;
 *  - a Preview store is a 404 until the operator's preview link opens it.
 * Rate limiting of wrong passwords is pinned in the gateway tests (the E2E stack raises the auth window for its one IP).
 */
const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";
const TENANT_ID = "00000000-0000-0000-0000-000000000001";
const ADMIN = { email: "admin@3commerce.local", password: "dev-admin-password-1" };
const PASSWORD = "e2e-members-only-2026";

interface Store {
  id: string;
  slug: string;
  name: string;
}

test.describe("Storefront visibility (ADR-0083)", () => {
  test("a password store shows its password page until the right password, then opens (noindex)", async ({ page, request }) => {
    await adminLogin(request);
    const store = await createStore(request, { visibility: 2, accessPassword: PASSWORD });
    try {
      await activate(request, store);

      await page.goto(`/${store.slug}`);
      const gate = page.getByTestId("storefront-password-gate");
      await expect(gate).toBeVisible();
      await expect(gate).toContainText(store.name);
      await capture(page, "storefront-password-page");

      await page.getByLabel("Store password").fill("not-the-password");
      await page.getByRole("button", { name: "Enter store" }).click();
      await expect(gate.getByRole("alert")).toContainText("That password is not right"); // not Next's route announcer

      await page.getByLabel("Store password").fill(PASSWORD);
      await page.getByRole("button", { name: "Enter store" }).click();
      await expect(page.getByRole("heading", { level: 1, name: store.name })).toBeVisible({ timeout: 15_000 });
      await expect(gate).toHaveCount(0);
      await capture(page, "storefront-password-unlocked");

      // The proof lives in an HttpOnly cookie for THIS store only.
      const access = (await page.context().cookies()).find((c) => c.name === `3c_sfa_${store.id.replace(/-/g, "")}`);
      expect(access?.httpOnly).toBe(true);
      // A store that is not open to everyone is never indexed.
      await expect(page.locator('meta[name="robots"]')).toHaveAttribute("content", /noindex/);

      // Other routes of the pinned store render normally now (not the password page).
      await page.goto("/search");
      await expect(page.getByTestId("storefront-password-gate")).toHaveCount(0);
    } finally {
      await archive(request, store);
    }
  });

  test("a private store is a 404, like an unknown one", async ({ page, request }) => {
    await adminLogin(request);
    const store = await createStore(request, { visibility: 4 });
    try {
      await activate(request, store);
      expect((await request.get(`${GATEWAY}/api/catalog/storefronts/public?slug=${store.slug}`)).status()).toBe(200);

      await setVisibility(request, store, 1); // the operator hides the live store
      expect((await request.get(`${GATEWAY}/api/catalog/storefronts/public?slug=${store.slug}`)).status()).toBe(404);
      const response = await page.goto(`/${store.slug}`);
      expect(response?.status()).toBe(404);
      await expect(page.getByRole("heading", { level: 1, name: store.name })).toHaveCount(0);
      await capture(page, "storefront-private-404");

      const unknown = await page.goto(`/e2e-no-such-store-${Date.now()}`);
      expect(unknown?.status()).toBe(404);
    } finally {
      await archive(request, store);
    }
  });

  test("a preview store is hidden until the operator's preview link opens it", async ({ page, request }) => {
    await adminLogin(request);
    const store = await createStore(request, { visibility: 4 });
    try {
      expect((await request.post(`${GATEWAY}/api/catalog/admin/storefronts/${store.id}/preview`)).ok()).toBeTruthy();
      expect((await page.goto(`/${store.slug}`))?.status()).toBe(404);

      const link = await request.post(`${GATEWAY}/api/catalog/admin/storefronts/${store.id}/preview-link`);
      expect(link.ok()).toBeTruthy();
      const { path } = (await link.json()) as { path: string };
      expect(path).toMatch(/^\/preview\/storefront\?token=/);

      await page.goto(path);
      await expect(page).toHaveURL(new RegExp(`/${store.slug}$`));
      await expect(page.getByRole("heading", { level: 1, name: store.name })).toBeVisible();
      await expect(page.locator('meta[name="robots"]')).toHaveAttribute("content", /noindex/);
      await capture(page, "storefront-preview-link");
    } finally {
      await archive(request, store);
    }
  });
});

async function adminLogin(request: APIRequestContext): Promise<void> {
  const login = await request.post(`${GATEWAY}/api/identity/login`, { data: ADMIN });
  expect(login.ok()).toBeTruthy();
}

async function createStore(request: APIRequestContext, opts: { visibility: number; accessPassword?: string }): Promise<Store> {
  const stamp = `${Date.now()}${Math.floor(Math.random() * 1000)}`;
  const slug = `e2e-vis-${stamp}`;
  const name = `E2E Visibility ${stamp}`;
  const created = await request.post(`${GATEWAY}/api/catalog/admin/storefronts`, {
    data: {
      tenantId: TENANT_ID,
      name,
      visibility: opts.visibility,
      accessPassword: opts.accessPassword ?? null,
      publicUrl: `http://localhost:3000/${slug}`,
      currency: "EUR",
      taxRegime: 2,
      taxRateBasisPoints: 2000,
    },
  });
  expect(created.status(), await created.text()).toBe(201);
  const id = ((await created.json()) as { id: string }).id;
  return { id, slug, name };
}

/** Takes the store live the way an operator does: a canonical domain, an active payment account, Preview → Activate. */
async function activate(request: APIRequestContext, store: Store): Promise<void> {
  const base = `${GATEWAY}/api/catalog/admin/storefronts/${store.id}`;
  expect((await request.post(`${base}/domains`, { data: { host: `${store.slug}.e2e.3commerce.localhost`, canonical: true } })).ok()).toBeTruthy();
  expect((await request.post(`${base}/preview`)).ok()).toBeTruthy();
  const account = await request.post(`${GATEWAY}/api/payments/admin/payment-accounts`, {
    data: {
      tenantId: TENANT_ID,
      storefrontId: store.id,
      name: "E2E visibility test account",
      provider: "stripe",
      mode: 1,
      isDefaultForStorefront: true,
      externalAccountRef: null,
    },
  });
  expect(account.ok(), await account.text()).toBeTruthy();
  const accountId = ((await account.json()) as { id: string }).id;
  expect((await request.post(`${GATEWAY}/api/payments/admin/payment-accounts/${accountId}/submit`)).ok()).toBeTruthy();
  expect((await request.post(`${GATEWAY}/api/payments/admin/payment-accounts/${accountId}/activate`)).ok()).toBeTruthy();
  // The payment signal reaches Catalog over the bus (ADR-0042): retry Activate until it is ready.
  await expect
    .poll(async () => (await request.post(`${base}/activate`)).status(), { timeout: 30_000, intervals: [500, 1_000] })
    .toBe(200);
}

async function setVisibility(request: APIRequestContext, store: Store, visibility: number): Promise<void> {
  const response = await request.put(`${GATEWAY}/api/catalog/admin/storefronts/${store.id}`, {
    data: {
      name: store.name,
      visibility,
      accessPassword: null,
      publicUrl: `http://localhost:3000/${store.slug}`,
      currency: "EUR",
      taxRegime: 2,
      taxRateBasisPoints: 2000,
    },
  });
  expect(response.ok(), await response.text()).toBeTruthy();
}

async function archive(request: APIRequestContext, store: Store): Promise<void> {
  await request.post(`${GATEWAY}/api/catalog/admin/storefronts/${store.id}/archive`);
}
