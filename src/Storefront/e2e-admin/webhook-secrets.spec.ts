import { test, expect } from "../e2e-support/fixtures";
import { capture } from "../e2e-support/screenshots";
import { loginAsAdmin } from "./helpers";

// Audit D2 / money F18 (ADR-0092): webhook signing secrets are platform staff only, and deactivating one asks first.
// The seed admin is platform staff (a MasterGlobal principal) with no second factor, so the step-up lets it through
// (no factor + a policy that requires none). The secret is registered for afterpay, a sandbox skeleton nothing in dev
// uses, so a run that stops half-way leaves no secret that could change how a Stripe webhook verifies.
test("a platform admin registers a webhook secret and deactivating it asks for a confirm first", async ({ page }) => {
  test.setTimeout(90_000);
  await loginAsAdmin(page);

  await page.goto("/security");
  await expect(page.getByRole("heading", { name: "Security", exact: true })).toBeVisible();
  const section = page.getByTestId("webhook-secrets");
  await expect(section.getByRole("heading", { name: /webhook signing secrets/i })).toBeVisible();

  const label = `e2e-d2-${Date.now()}`;
  const secret = `whsec_e2e_${crypto.randomUUID().replaceAll("-", "")}`;
  await section.locator("select").selectOption("afterpay");
  await section.getByPlaceholder("whsec_…").fill(secret);
  await section.getByPlaceholder("label (optional)").fill(label);
  await section.getByRole("button", { name: "Add secret" }).click();
  await expect(page.getByText("Secret registered.")).toBeVisible();

  // Listed masked, as a platform secret (no payment account) — the raw value is never shown again.
  const row = section.locator("tr", { hasText: label });
  await expect(row).toContainText("afterpay");
  await expect(row).toContainText("platform");
  await expect(row).toContainText("active");
  await expect(row).not.toContainText(secret);
  await capture(section, "webhook-secrets");

  // The first click only arms the button; Cancel disarms it and the secret stays active.
  await row.getByRole("button", { name: "Deactivate" }).click();
  await expect(row.getByRole("button", { name: "Confirm deactivate" })).toBeVisible();
  await row.getByRole("button", { name: "Cancel" }).click();
  await expect(row.getByRole("button", { name: "Deactivate" })).toBeVisible();
  await expect(row).toContainText("active");

  // Armed again and confirmed: retired.
  await row.getByRole("button", { name: "Deactivate" }).click();
  await row.getByRole("button", { name: "Confirm deactivate" }).click();
  await expect(page.getByText("Secret deactivated.")).toBeVisible();
  await expect(row).toContainText("deactivated");
  await expect(row.getByRole("button", { name: /deactivate/i })).toHaveCount(0);
});
