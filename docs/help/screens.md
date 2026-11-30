# UI screens

Every storefront and admin screen with its buttons and what each is for — captured **live in a real
browser** (Playwright) against a seeded stack, so they stay accurate to the code. Open
[screens.html](./screens.html) for the full gallery. For audience-specific demo narration,
connect these screenshots to [Selling information](./selling-information.md).

Regenerate after a UI change:

```bash
# stack up (gateway :8080), storefront :3000, admin :5200, catalog seeded
cd src/Storefront
GATEWAY_URL=http://localhost:8080 pnpm test:e2e --project=storefront -g screenshots
GATEWAY_URL=http://localhost:8080 pnpm test:e2e --project=admin -g screenshots
# the specs archive each run into test-artifacts/screenshots/runs/<runId>/ (capture());
# they do NOT write the wiki folder. Review with: node scripts/screenshots/shots.cjs compare --diff
# wiki images change only via: node scripts/screenshots/shots.cjs promote <runId>  (-> docs/help/assets/screenshots/)
```

- **Storefront** (`:3000`): home, search, product detail, cart (with discount / promotion /
  free-shipping rows), checkout (with selectable payment methods, the **coupon-code box**, the billing address and the
  optional **business purchase** block — company name + tax ID, ADR-0063 P3, prefilled from the account's saved
  business details, P3b), sign in, register, account (incl. the **Business details** section, ADR-0063 P3b, and each saved card's **billing address**, mem_2 — which also fills checkout's billing),
  privacy/consent settings.
- **Admin** (`:5200`): sign in, dashboard, orders, ledger (per-currency balances + a filterable
  Journal-entries feed — full date/time, Start/End date, Storefront, Currency), RMA queue, entities &
  suppliers, imports, Xero sync &amp; mappings, roles & permissions, operator users, mission control (live
  activity timeline, message-bus stats, and the **Scheduled jobs** manager — Run now / Pause / Edit),
  commerce ops (storefront lifecycle + product publication via a catalog dropdown, and the
  storefront-wide **Discount %** field/column), catalog editor,
  **currencies** (the managed registry with per-currency decimals), offers, **promotions**
  (threshold promotions and coupon codes — Code, Threshold, Reward, Combinable, Window and
  Redemptions columns), payment accounts, **subscriptions** (renewal history with each period's
  charge, its refund state and a **Refund** action — full or partial, with a reason and a confirm
  step; `admin-subscription-charge-refund.png`), supplier
  payouts, and **security** (MFA enrollment, tenant MFA policy, webhook signing secrets).

Pricing-related screens are explained end-to-end in
[Pricing & promotions](./pricing-and-promotions.md).
