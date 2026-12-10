import fs from "node:fs";
import path from "node:path";
import { request as pwRequest } from "@playwright/test";

/**
 * Warehouse stock for the specs that check out (audit C6). Since ADR-0078 every checkout HOLDS the warehouse stock it
 * buys and a paid order consumes it, so on a long-lived dev database the products the specs buy drain run after run —
 * until checkout answers 409 OutOfStock and every spec that needs an order fails. The seed tops the E2E products up on
 * each run; these helpers make a spec independent of whatever an earlier run left: before a checkout, make sure the
 * line it buys has at least {@link MIN_SELLABLE} units sellable (on-hand minus what is held) — topping up through the
 * Fulfillment inventory API (the single stock owner), never by editing a database.
 *
 * Only lines Fulfillment already tracks stock for are topped up: a dropship / digital line holds no stock, and creating
 * an inventory item for one would change what the storefront shows for it.
 */
const GATEWAY = process.env.GATEWAY_URL ?? "http://localhost:8080";
const ADMIN = { email: "admin@3commerce.local", password: "dev-admin-password-1" };
const NO_VARIANT = "00000000-0000-0000-0000-000000000000";

/** Units a spec's checkout finds sellable at least — far more than one spec run buys. */
export const MIN_SELLABLE = 50;

/** A cart line to cover: a product, and its variant (`undefined` = every variant Fulfillment tracks). */
export type StockLine = { productId: string; variantId?: string | null };

type StockRow = { locationId: string; productId: string; variantId: string | null; onHand: number; available: number };
type Location = { id: string; status: string };

/** Top up every line to at least `min` sellable units. Throws (with the step and body) if a top-up is refused. */
export async function ensureSellableStock(lines: StockLine[], min = MIN_SELLABLE): Promise<void> {
  if (!lines.length) return;
  const admin = await pwRequest.newContext();
  try {
    const login = await admin.post(`${GATEWAY}/api/identity/login`, { data: ADMIN });
    if (!login.ok()) throw new Error(`stock top-up: admin login → ${login.status()}: ${await login.text()}`);

    const locations = await admin.get(`${GATEWAY}/api/fulfillment/admin/inventory/locations`);
    if (!locations.ok()) throw new Error(`stock top-up: locations → ${locations.status()}: ${await locations.text()}`);
    // Only stock at an active location is sellable (Fulfillment's reservation skips the others).
    const active = new Set(((await locations.json()) as Location[]).filter((l) => l.status === "Active").map((l) => l.id));

    for (const line of lines) {
      const res = await admin.get(`${GATEWAY}/api/fulfillment/admin/inventory/stock?productId=${line.productId}`);
      if (!res.ok()) throw new Error(`stock top-up: stock of ${line.productId} → ${res.status()}: ${await res.text()}`);
      const rows = ((await res.json()) as StockRow[]).filter((r) => active.has(r.locationId));

      // One top-up per variant: the line's own, or every tracked variant of the product.
      const wanted = line.variantId === undefined ? undefined : normalise(line.variantId);
      const variants = new Map<string | null, StockRow[]>();
      for (const row of rows) {
        const variant = normalise(row.variantId);
        if (wanted !== undefined && variant !== wanted) continue;
        variants.set(variant, [...(variants.get(variant) ?? []), row]);
      }

      for (const [variantId, items] of variants) {
        const available = items.reduce((sum, r) => sum + r.available, 0);
        if (available >= min) continue;
        // Raise the fullest item's on-hand by the shortfall (on-hand stays above what its holds keep).
        const item = items.reduce((a, b) => (b.onHand > a.onHand ? b : a));
        const set = await admin.post(`${GATEWAY}/api/fulfillment/admin/inventory/stock`, {
          data: { locationId: item.locationId, productId: line.productId, variantId, onHand: item.onHand + (min - available) },
        });
        if (!set.ok()) {
          throw new Error(`stock top-up: ${line.productId}/${variantId ?? "-"} → ${set.status()}: ${await set.text()}`);
        }
      }
    }
  } finally {
    await admin.dispose();
  }
}

/** The line a cart response holds for `productId` (the variant the cart chose: without one it picks the cheapest). */
export function cartLine(cart: unknown, productId: string): StockLine {
  const items = (cart as { items?: Array<{ productId: string; variantId?: string | null }> })?.items ?? [];
  const item = items.find((i) => i.productId === productId);
  return { productId, variantId: item ? (item.variantId ?? null) : undefined };
}

/** The seeded E2E products the storefront specs buy from the warehouse (scripts/dev-dummy-data.sh scenario matrix). */
const WAREHOUSE_SCENARIOS = ["physical-warehouse-flat", "physical-multi-variant-tiered", "bundle-mixed-physical"];

/** Every variant of the seeded warehouse scenario products, from the seed's fixture manifest (none = not seeded). */
export function seededWarehouseLines(): StockLine[] {
  const manifestPath = path.resolve(__dirname, "..", "..", "..", ".run", "dev-dummy-data", "fixtures.json");
  if (!fs.existsSync(manifestPath)) return [];
  const manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8")) as { products?: Record<string, { id?: string }> };
  return WAREHOUSE_SCENARIOS.map((code) => manifest.products?.[code]?.id)
    .filter((id): id is string => !!id)
    .map((productId) => ({ productId }));
}

function normalise(variantId: string | null | undefined): string | null {
  return !variantId || variantId === NO_VARIANT ? null : variantId.toLowerCase();
}
