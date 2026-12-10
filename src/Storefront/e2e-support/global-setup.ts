import { ensureSellableStock, seededWarehouseLines } from "./stock";

/**
 * Once per Playwright invocation (every project): top up the seeded warehouse E2E products the storefront specs buy
 * through the UI (audit C6) — a long-lived dev database drains them run after run, since every checkout holds stock
 * (ADR-0078). Best effort: with no seed manifest (an import-only stack) there is nothing to top up, and a stack that
 * is not up fails the specs themselves with a clearer message than a setup error would.
 */
export default async function globalSetup(): Promise<void> {
  const lines = seededWarehouseLines();
  if (!lines.length) return;
  try {
    await ensureSellableStock(lines);
  } catch (err) {
    console.warn(`[global-setup] warehouse stock top-up skipped: ${(err as Error).message}`);
  }
}
