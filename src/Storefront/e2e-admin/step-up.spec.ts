import { test, expect } from "../e2e-support/fixtures";
import { capture } from "../e2e-support/screenshots";
import { totp } from "./helpers";

const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";
const SEED_ADMIN = { email: "admin@3commerce.local", password: "dev-admin-password-1" };
// The gateway caches a session's introspection for up to 60 s (ADR-0012): wait that out after enrolling, so the
// browser's session carries the new "enrolled" MFA posture.
const GATEWAY_SESSION_CACHE_MS = 61_000;

// ADR-0085 (audit B6, D7): a sensitive admin action needs a second-factor check in the last 10 minutes. The shared seed
// admin has no factor (so every other admin suite signs in with a password and is exempt), so this spec makes its own
// admin through the Development-only POST /api/identity/dev/admins, signs it in with a password, THEN enrols it in TOTP
// from a separate API session — the browser's session now belongs to an enrolled user with no strong verification.
// Creating a role asks for a code (the step-up dialog); a wrong code is refused with a message; the right one creates
// the role. Deleting it right after needs no second prompt: the step-up is fresh for 10 minutes.
test("an RBAC change asks for a fresh authenticator code, then goes through", async ({ page, playwright }) => {
  test.setTimeout(180_000);

  // 1. A throwaway admin (Development-only endpoint, called as the seed admin).
  const seed = await playwright.request.newContext({ baseURL: GATEWAY });
  expect((await seed.post("/api/identity/login", { data: SEED_ADMIN })).ok()).toBeTruthy();
  const email = `stepup-${Date.now()}@3commerce.local`;
  const password = `step-up-${crypto.randomUUID()}`;
  const created = await seed.post("/api/identity/dev/admins", { data: { email, password } });
  test.skip(created.status() === 404, "POST /api/identity/dev/admins is mapped only in Development");
  expect(created.status(), await created.text()).toBe(201);
  await seed.dispose();

  // 2. The browser signs in with the password (no factor yet: no MFA prompt at sign-in).
  await page.goto("/login");
  await page.getByLabel("Email").fill(email);
  await page.getByLabel("Password").fill(password);
  await page.getByRole("button", { name: /sign in/i }).click();
  await expect(page.getByRole("heading", { name: /dashboard/i })).toBeVisible();
  const signedInAt = Date.now();

  // 3. Enrol TOTP from a second session, confirming with the PREVIOUS step's code (each step works once).
  const api = await playwright.request.newContext({ baseURL: GATEWAY });
  expect((await api.post("/api/identity/login", { data: { email, password } })).ok()).toBeTruthy();
  const begin = await api.post("/api/identity/mfa/enroll/begin", { data: {} });
  expect(begin.ok(), await begin.text()).toBeTruthy();
  const { secretBase32 } = (await begin.json()) as { secretBase32: string };
  const confirm = await api.post("/api/identity/mfa/enroll/confirm", { data: { code: totp(secretBase32, Date.now() - 30_000) } });
  expect(confirm.ok(), await confirm.text()).toBeTruthy();
  await api.dispose();

  // 4. Let the gateway's cached introspection of the browser's session expire. Leave the live Blazor dashboard first: a
  // circuit left idle for a minute may reconnect/reload itself, and a page navigation of its own in flight aborts the
  // goto below (net::ERR_ABORTED, audit E15). The wait itself is a known TTL, not a guess, so it stays a timed wait.
  await page.goto("about:blank");
  const wait = signedInAt + GATEWAY_SESSION_CACHE_MS - Date.now();
  if (wait > 0) await page.waitForTimeout(wait); // e2e-sleep-ok: a known server-side TTL (the 60 s introspection cache), not a guess

  // 5. Create a role: the gateway answers 403 step_up_required and the Admin opens the step-up dialog.
  await page.goto("/rbac");
  await expect(page.getByRole("heading", { name: /roles & permissions/i })).toBeVisible();
  const roleName = `Step-up E2E ${Date.now()}`;
  const roleKey = `stepup-e2e-${Date.now()}`;
  await expect(async () => {
    await page.getByRole("button", { name: /new role/i }).click();
    await expect(page.getByLabel("Name", { exact: false }).first()).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: 20_000 });
  await page.getByLabel("Name", { exact: false }).first().fill(roleName);
  await page.getByLabel("Key", { exact: false }).first().fill(roleKey);
  await page.getByRole("button", { name: /save role/i }).click();

  const dialog = page.getByRole("dialog", { name: /confirm it's you/i });
  await expect(dialog).toBeVisible();
  await expect(dialog.getByLabel("Authenticator code")).toBeFocused();
  await capture(dialog, "step-up-dialog");

  // A wrong code: refused, the dialog stays with a message (it counts toward the lockout — 1 of 5).
  const valid = new Set([-1, 0, 1].map((o) => totp(secretBase32, Date.now() + o * 30_000)));
  const wrong = ["135791", "246802", "975310"].find((c) => !valid.has(c))!;
  await dialog.getByLabel("Authenticator code").fill(wrong);
  await dialog.getByRole("button", { name: /verify and continue/i }).click();
  await expect(dialog.getByRole("alert")).toContainText(/didn't work/i);

  // The right code: verified, the role is created, the dialog closes.
  await dialog.getByLabel("Authenticator code").fill(totp(secretBase32));
  await dialog.getByRole("button", { name: /verify and continue/i }).click();
  await expect(dialog).toBeHidden();
  await expect(page.getByText(`Role '${roleName}' saved.`)).toBeVisible();
  const row = page.locator("tr", { hasText: roleKey });
  await expect(row).toBeVisible();

  // 6. Fresh for 10 minutes: deleting the role asks nothing more.
  await row.getByRole("button", { name: /delete/i }).click();
  await row.getByRole("button", { name: /confirm/i }).click();
  await expect(page.getByText(`Deleted role '${roleName}'.`)).toBeVisible();
  await expect(dialog).toBeHidden();
});
