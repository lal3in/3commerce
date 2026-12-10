# Admin operations

The internal operator console — a **Blazor Server** app at
**`http://localhost:5200`** (ADR-0019). It holds no service references and no
database access: every screen calls the YARP gateway through `GatewayClient`,
forwarding the operator's `3c_session` cookie. The **`admin` role is required** on
all pages.

Strategic communicator note: the Admin console is the proof surface for the platform's
operator-grade story — controlled supplier/entity setup, RBAC, offers, payments,
payouts, Xero mappings, RMAs/refunds, ledger visibility, and mission control. See
[Selling information](./selling-information.md) for external positioning and claim boundaries.

## Network posture & auth pipeline

`Program.cs` wires the request pipeline as: **IP allowlist → static files →
antiforgery → authentication → authorization**.

- **IP allowlist** (`Services/IpAllowlistMiddleware.cs`): runs before auth. Reads
  `Admin:AllowedIPs` (comma-separated IPs/CIDRs). **Empty = allow all** (local dev
  default). Non-matching IPs get `403 Forbidden`.
- **Cookie auth**: the admin app keeps its **own** auth cookie; the gateway session
  token is stored inside it as a `3c_session` claim and forwarded to the gateway on
  every call.

---

## New operator surfaces (platform expansion)

> These nav items are live alongside the classic MVP screens below. They are
> tenant-scoped — most take a **Tenant ID** field (the seeded default is
> `00000000-0000-0000-0000-000000000001`). Every action button surfaces the real
> API failure reason (validation `errors`, then `detail`, then `title`, unwrapped by
> `Services/GatewayError.cs`); interactive pages set their success/error banner
> **after** the follow-up reload so the message survives the refresh, and prerender
> is disabled on interactive pages so no button is dead before its circuit connects.

- **Entities & suppliers** (`/entities`, `Components/Pages/Entities.razor`) — list
  and create tenant party records (companies, people, trusts…), run the supplier
  **verification lifecycle** (Draft → submit-verification → verify → activate →
  suspend/archive; buttons carry state-prerequisite tooltips so **Activate** is
  reachable), and work the **supplier change-request approval queue**. Maker-checker
  is enforced, with a **tenant-admin exemption** (ADR-0025 amendment): a **non-admin**
  requester still cannot approve their own request, but a **tenant admin may
  self-approve** — the deciding operator differs from the requester only when the
  requester is not an admin, and **Reject requires a reason of 8–500 characters**. The
  domain (`SupplierChangeRequest.Approve`, `approverIsAdmin`) enforces this server-side,
  not the UI. The page loads `/api/identity/me` to know who "you" are, and
  unwraps `ValidationProblem` errors into the banner (e.g. "Only active suppliers can
  be suspended."). Backed by the **Entity** service (`/api/entity/...`).
- **Suppliers** (`/suppliers`, `Components/Pages/Suppliers.razor`) — the **complete
  per-supplier console**: everything managing one supplier without leaving for the
  generic Entities page (PR #249). Pick a supplier, then in one place:
  - **Identifiers** — view/add/verify the entity's **ABN/ACN/GST/Other** identifiers
    (onboarding readiness needs a *verified* ABN or ACN).
  - **Contacts** — view/add contact methods (an exact-duplicate purpose+kind+value is
    rejected 400 — the domain dedupe guard, see below).
  - **Addresses** — view/add, including the **Warehouse** address.
  - **Onboarding lifecycle** — submit-verification / verification-complete / activate /
    suspend / archive, plus the one-click **Approve** shortcut
    (`POST /api/entity/entities/{id}/suppliers/activate`, disabled once Active — this is
    what makes its offers count, ADR-0048), all with a **readiness banner**.
  - **Change requests** — review and approve/reject this supplier's maker-checker
    requests (subject to the tenant-admin self-approve exemption, ADR-0025).
  - **Per-variant supplier cost** — a prominent, bordered, count-badged table lists
    every product/variant the supplier supplies (its Offers, via
    `GET /api/catalog/admin/offers?tenantId=...&supplierId=...`); a product-level offer
    (null variant) shows the product title, and each row's cost input writes
    `Offer.SupplierCostMinor` (`PUT /api/catalog/admin/offers/{id}`).
    **This is the only place supplier cost is edited** — it is COGS (what the platform
    pays the supplier), shown read-only on the Catalog product editor and the `/offers`
    form, distinct from the sell price. The offers list has a stable secondary sort
    (`ThenBy id`) so equal-priority rows render in a fixed order, and offers are unique
    on the full key `(Tenant, Product, Variant, Supplier, Storefront)` so each
    product/variant appears once. See
    [Supplier functionality & management](./supplier-functionality.md).
- **Roles & permissions** (`/rbac`, `Components/Pages/Rbac.razor`) — the dynamic
  RBAC console: view the code-defined permission registry and the tenant's roles
  (seeded catalog: admin/ops/finance/support/merchandiser/customer), editable and
  clonable. Changes are enforced by the Identity/Authz **PDP** and re-evaluate
  active sessions (ADR-0025).
- **Commerce ops** (`/commerce-ops`, `Components/Pages/CommerceOps.razor`) —
  storefront lifecycle, domains, and product-publication operations, plus links into
  the payment/pricing setup pages. The **Product publication** section picks the product
  from a **catalog dropdown** (`/api/catalog/admin/products`), then Assign product /
  Product readiness / Publish / Unpublish act on it; the assigned-products table has a
  per-row Enable/Disable, and Publish is gated by product readiness (priced in the store
  currency, a visible variant, an image, a fulfillment source, and — for physical
  products — weight + dimensions). The create form and the per-storefront **Manage**
  form both carry a **Discount %** field (0–100, two decimals) — the **storefront-wide
  items discount**: it is entered as a percentage, stored as basis points
  (`discountBasisPoints`, 0–10000), and shown in the table's **Discount** column ("—"
  when none). It is deducted from the **items' subtotal only** at checkout — never
  shipping, never tax — on top of whatever offer or catalog price each line resolved to,
  and it is **not** governed by a promotion's combinable flag (it always applies, and
  stacks additively with any promotion, jointly capped at the subtotal). It rides
  `StorefrontConfigChanged` into Ordering's `StorefrontTaxCopy` and is carried when a
  storefront is duplicated. Full chain: [Pricing & promotions](./pricing-and-promotions.md).
  The per-storefront **Manage** form closes and
  resets after a successful save (a failed save stays open for retry); a failed
  **Preview** or **Activate** fetches `/readiness` and renders the concrete blocker
  checklist under the error banner (e.g. "at least one domain", "one canonical
  domain") instead of the generic ProblemDetails title.
- **Offers & pricing** (`/offers`, `Components/Pages/Offers.razor`) — Catalog Offer
  CRUD for `(product/variant × supplier)` supply profiles: supply category,
  fulfilment type, price, pricing model, billing period, tiers, priority, and active
  state, plus **storefront scope** (`StorefrontId`, blank = all storefronts of the
  offer's currency) and an **active window** (`ActiveFrom`/`ActiveUntil`). An **active,
  in-window** offer for a line's storefront + currency sets the **charged** price at
  checkout **and** the price **shown** on the storefront (shown == charged, ADR-0047),
  overriding the catalog shelf price without a price-drift 409. The **New-offer** form
  picks **Product**, **Variant**, and **Supplier** from **live-data dropdowns** (not
  free-text GUIDs, PR #253): a filterable product `<select>` (`Title — shortId`), a
  **dependent** variant `<select>` that reloads the chosen product's variants and
  offers an explicit **"(all variants)"** option (a product-level offer, `VariantId =
  null`), and a supplier `<select>` of onboarding entities. All three are immutable
  after creation (rendered as disabled read-only inputs when editing). Offers are
  unique on `(Tenant, Product, Variant, Supplier, Storefront)`; creating an exact-key
  duplicate is rejected 400. The offer's **supplier cost** (COGS) is shown
  **read-only** here — it is edited only on the **Suppliers** page. See
  [Supplier functionality & management](./supplier-functionality.md).
- **Promotions** (`/promotions`, `Components/Pages/Promotions.razor`) — threshold
  promotions and coupon codes ([ADR-0051](../adr/0051-threshold-promotions-and-combinability.md) /
  [ADR-0052](../adr/0052-coupon-codes-and-redemption-limits.md)), backed by
  `GET/POST /api/catalog/admin/promotions` and `PUT .../{id}`. Filter by **Tenant ID**
  and optionally a **Storefront**; **New promotion** opens a modal with four groups:
  - **Identity** — Name (the shopper-visible label on the cart/checkout summary),
    Currency, **Scope** (*Whole cart* or *One product*, immutable after creation; the
    product picker is a filterable search enabled only for product scope) and Active.
  - **Threshold** — **Minimum amount** (major units in the promotion's own currency —
    never converted) and/or **Minimum quantity**. Set both and **both must be met**
    (AND). Measured on the **item value the shopper is charged** — the effective offer
    price × qty — **excluding tax, shipping and fees**, and *before* the
    storefront-wide discount.
  - **Reward & combinability** — **Free shipping** and/or a discount that is a
    **Percent off** *or* a **Fixed discount**, never both; at least one reward is
    required. **Combinable** stacks with other combinable promotions; unchecked =
    **Exclusive**. The engine keeps whichever branch gives the shopper more.
  - **Coupon** — a **Code** (optional; blank = the promotion applies automatically),
    **Max redemptions** and **Max per customer** (both blank = unlimited; single-use is
    simply `1`). A code makes the promotion apply **only** when the shopper enters it;
    it is stored trimmed **UPPERCASE**, is **unique per tenant** (a duplicate is a 400
    naming the owning promotion), and a code-gated promotion needs **no threshold** —
    the code is the gate. Removing the code from a thresholdless coupon is refused (it
    would become a store-wide sale).

  The table lists **Name · Code** ("Automatic" when none) **· Scope · Product ·
  Storefront · Threshold · Reward · Combinable · Window · Redemptions · Status**. The
  **Redemptions** column merges Ordering's
  `GET /api/ordering/admin/promotion-redemptions` onto the Catalog list — two read
  APIs joined in the UI, never a cross-service DB query — and counts **reserved** holds
  as used, because a reservation is already unavailable to anyone else. Saving
  republishes `PromotionChanged`, so the promotion applies at checkout as soon as
  Ordering's `PromotionCopy` projection lands. Editing is partial and opt-in:
  `applyScope`, `applyCode` and `applyUsageLimits` each guard a group, because `null`
  is meaningful on all of them (no code = automatic, no limit = unlimited). Full
  behaviour: [Pricing & promotions](./pricing-and-promotions.md).
- **Payment accounts** (`/payment-accounts`, `Components/Pages/PaymentAccounts.razor`) —
  Payments-owned tenant/storefront payment accounts: create Draft accounts, submit,
  readiness-gated activate, suspend, and archive. Each row also offers **Edit** (an
  inline form — the name is always editable; provider/mode inputs are disabled with a
  tooltip while the account is Active, so suspend first) and **Make default** (sets
  the tenant's default account and clears every sibling in one tenant-scoped
  transaction; exactly one default, shown by the ★ column; an Archived account cannot
  become default). **Activating** an account also (re)registers the provider's webhook
  endpoint at `{Payments:WebhookBaseUrl}/webhooks/{provider}` and rotates the new
  signing secret in (additive — prior secrets stay valid during cutover, so no
  in-flight webhook is dropped); **suspending** disables that endpoint. This keeps
  notifications flowing even though a profile's webhook URL changes across the
  activate/suspend cycle.
- **Supplier payouts** (`/supplier-payouts`, `Components/Pages/SupplierPayouts.razor`) —
  tokenized/masked supplier bank-account setup and active payout instructions. A
  **supplier dropdown** (loaded from `/api/entity/entities`, filtered to Active
  entities; manual GUID entry remains as a fallback) replaces free-typing an id.
  Bank accounts: create → approve/reject/archive plus **Edit** — label-only changes
  keep the account Active; changing banking identity (country / masked routing /
  masked account / vault token) **resets an Active or Rejected account to
  PendingApproval** for re-approval (with a re-approval message). Payout instructions:
  create (the supplier id is taken from the selected bank account so it can't
  mismatch) plus **Edit** (numeric-enum cadence and/or re-point `bankAccountId`; the
  target must be Active). Raw bank details are never entered — only vault token refs
  and masked display values are stored.
- **Xero mappings** (`/xero-mappings`, `Components/Pages/XeroMappings.razor`) —
  ledger-account to Xero-account mapping CRUD with tenant-default, storefront,
  category, supplier, and product override precedence. The **Scope** select carries
  numeric values 1–5 and sends the number on the wire (the platform numeric-enum
  invariant — the earlier string-scope path 400'd on save); **Edit** maps the
  response's scope name back to its numeric value and re-shows the target id.
- **Supplier Portal** (separate app, `:5300`) — suppliers sign in to view
  readiness, upload stock feeds, and raise **change requests** that operators approve
  here. A **My details** page
  (`Components/Pages/MyDetails.razor`) with the **approval lock** — a supplier edits
  its details **directly** while not yet approved
  (`Draft`/`PendingVerification`/`PendingApproval`); once an admin **Approves** it
  (`Active`), direct edits are locked server-side and every change goes through a
  maker-checker `SupplierChangeRequest` (ADR-0025). My details also renders the
  supplier's **identifiers** labelled **ABN/ACN/GST/Other** with verification status;
  while onboarding the supplier can add identifiers directly
  (`POST /api/entity/entities/suppliers/me/identifiers`, guarded by the same
  server-side approval lock), and once Active they are read-only and go through the
  change-request flow. Also a **Warehouse** page
  (`Warehouse.razor`) where a warehouse supplier manages its warehouse address under the
  same approval lock (feeding "Collect at warehouse" checkout, ADR-0049), and an
  **Orders** page (`Orders.razor`) listing the orders it fulfils with a **mark
  delivered** action (`Confirmed → Delivered`; the operator approval queue for
  warehouse-address change requests is the same maker-checker queue on `/entities`). See
  [Supplier functionality & management](./supplier-functionality.md).
- **Security** (`/security`, `Components/Pages/Security.razor`) — three sections:
  **Your second factor (TOTP)** (Enable MFA → add the secret/otpauth URI to an
  authenticator app → confirm with a code → **recovery codes shown once**, store
  them); **Tenant MFA policy** (admin-only `GET/PUT /api/identity/mfa/policy`; the
  effective policy is the max of the platform floor `Mfa:PlatformMinimum` and the
  tenant setting); and **Webhook signing secrets** (per-provider registry —
  add/deactivate; secrets are **always masked** `first4…last4` in responses;
  rotation-safe: active secrets are tried newest-first so rotating never drops
  webhooks).
- **Mission control** (`/mission-control`, `Components/Pages/MissionControl.razor`) —
  the **Activity timeline** (central Audit projection — admin mutations across
  Catalog, Payments, Entity, Identity, Support, and Ordering now emit audit events,
  so it is populated during real operations), the **Scheduled-Job Manager** (a
  cross-service view from the Workflow registry — each job shows its owning service,
  cron schedule, next fire time, last run status/**duration**, and state; failed
  runs are retried up to a configurable bound). Operators have **full control** per
  job: **Run now**, **Pause/Resume**, and **Edit schedule** (cron, validated) —
  changes route to the owning service and survive restarts (persisted schedule
  overrides). Every service's jobs appear automatically (e.g. `daily-journal`,
  `subscription-auto-renew`, `usage-charge-retry`, `ledger-trial-balance`, `usage-period-close`, `scheduled-publish`). There is
  also a live **Message bus** section (read-only RabbitMQ management API:
  queue/consumer/ready/unacked/dead-letter KPI cards, a red dead-letter table when
  any `*_error`/`*_skipped` queue holds messages, and a busiest-queues top-10;
  unreachable broker degrades to a hint), and **Consoles** links (Grafana RED
  dashboard, RabbitMQ management). Data comes via owning-service APIs only.
- **CLI** (`src/Cli`, `dotnet tool`) — the same operations from a terminal,
  Gateway-only, with explicit `--tenant` scope. `auth login` (with `--code` for
  MFA-enrolled accounts) persists the opaque session to `~/.3commerce/config.json`
  (mode `0600`); `auth whoami`/`auth logout` round out the session. Every command
  group (rbac/entity/supplier/storefront/catalog/payment/payout/xero) issues real
  gateway HTTP; mutations take `--body` raw-JSON passthrough.

### Digital supply & billing (Phase 7)

Composable supply (ADR-0028) lets one product be sold physical, digital, subscription,
or metered — the **Offer** carries the price model, and confirmation issues the right
artifact. These operator surfaces are HTTP today (admin app screens follow); see
`docs/api/api_contracts_index.md` for the full contracts.

- **Price models on offers** — the `/offers` admin page uses `POST/PUT
  /api/catalog/admin/offers[/{id}]` to create/update supply profiles and set
  `pricing_model` (`OneTime`/`Subscription`/`UsageBased`/`Tiered`), `billing_period`
  (`Once`/`Monthly`/`Yearly`), and graduated `tiers` (`from_quantity` →
  `unit_price`). `PriceFor(qty)` rates flat or per-tier-block; subscriptions price
  per period.
- **Entitlements** (`GET /api/entitlement/admin/entitlements`) — a confirmed digital/service
  line issues an `Entitlement` (Subscription/License/Download/ApiAccess/ServiceAccess)
  **instead of a shipment**. Filter by tenant / order / email.
- **Subscriptions** (`GET /api/payments/admin/subscriptions`, `POST …/{id}/renew|cancel`) —
  a recurring line sets one up on confirm (first period paid with the order). Its price is
  each renewal's price for the **whole line** (unit × quantity less the line's renewal
  discount). **Renew** charges the period via the payment rail and advances **only when the
  charge settles**; a declined charge, one the bank wants the customer to authenticate (the
  customer is emailed), or a provider error → **PastDue** (dunning) — the period does not
  advance and nothing is booked. **Dunning:** the nightly auto-renew retries a past-due
  subscription on days 1, 3 and 7 after the first failure (same amount, a fresh payment
  attempt each time) and cancels it when the day-7 retry fails; the customer is emailed each
  time with a link to the storefront **complete payment** page (`/account/subscriptions/{id}/pay`),
  where they can authenticate (3-D Secure) or pay with another saved card. **Renew** retries
  the period at once; the API shows the failure reason, next retry and cancellation date.
  **Cancel** ends it. **Refunds and disputes of a renewal:** each settled renewal is a payment of
  its own. `GET …/admin/subscriptions/{id}` shows its `chargeReference` (`renew-<id>-<period>`), and
  `POST /api/payments/admin/refunds` with that `chargeReference` refunds it, fully or in parts.
  The tax its entry booked is reversed, and the order itself stays as it is. A usage charge is refunded
  the same way by its `overage-…` / `autoload-…` reference (no order id needed).
  **In the admin** (`/subscriptions`, expand a row): the renewal history shows each period's **Charge**
  (its reference; period 1 reads *Order* — the order paid it, so refund it from **Orders**) and its
  **Refunds** state — *Not refunded*, *Partially refunded* (with the amount refunded so far),
  *Refunded* or *Disputed*. **Refund** on a settled, undisputed period opens a form prefilled with a
  full refund of what is left: change the amount for a partial refund (at most what is left; the price
  is the final price, so the amount is what the customer gets back, tax included, and the tax share is
  reversed in proportion), give a **reason** (required, recorded in the audit log), then press
  **Refund** and **Confirm refund of …**. The page calls `POST /api/payments/admin/refunds` with the
  charge's `chargeReference` and an `Idempotency-Key`, the same admin-role permission as an order
  refund, then re-reads the charge until the refund shows. The admin has no list of usage charges yet,
  so a usage charge is refunded through the API only.

  ![Subscriptions — a renewal's charge partially refunded](assets/screenshots/admin-subscription-charge-refund.png)
- **Usage metering** (`POST /api/usage/admin/usage/provision|record`,
  `…/balances/{id}/bill-overage`, `GET …/balances`) — **provision** an allowance + overage
  price, **record** append-only usage (the balance is kept incrementally; access is **gated**
  when overage is off and the allowance is spent), then **bill-overage** to charge the
  unbilled overage via the rail (idempotent — re-billing without new usage is a no-op).
  Overage and automatic top-ups are charged to the customer's **default saved card**. A top-up
  with no saved card is skipped, and the customer is emailed to add one. A **declined** usage
  charge is retried on days 1, 3 and 7. Each time, the customer is emailed a link to the storefront
  **complete payment** page (`/account/usage-charges/{reference}/pay`). On that page they can
  authenticate (3-D Secure) or pay with another saved card. Unpaid usage charges are also listed
  on their account page. Paying one releases the credit and the hold on their usage.

### Ship-to allowlist & per-country ship rules

Two layers control **where** a storefront ships and **how tax/shipping are charged
per product per destination**. Both are tenant-scoped and both flow Catalog → Ordering
via events (ADR-0008: no cross-service reads) — Ordering applies them at checkout from
its own local read copies.

- **Ship-to allowlist (storefront-wide, all-or-nothing).** Each storefront carries a
  `ShipToCountries` list (ISO-2 codes; empty = ship anywhere). Set it on the
  **Commerce ops** storefront **Manage** form. Checkout **rejects** an order whose
  ship-to country is outside a non-empty allowlist, and the storefront checkout country
  picker is limited to served countries. The list rides `StorefrontConfigChanged` into
  Ordering's `StorefrontTaxCopy`.

- **Per-country ship rules (per-product, finer-grained).** For logistics/tax treatment
  that varies by destination (courier already covers shipping, a destination is
  tax-exempt for that product), each product carries a `ShipRules` collection. A rule
  targets one destination — an **ISO-2 country**, or **`*`** meaning the whole-world
  default — and declares two booleans:
  - `ChargeDestinationTax` — when **false**, that product's line is **excluded from the
    destination tax base** for that country.
  - `ShippingCovered` — when **true**, shipping is already covered for that product to
    that country; when **every** line in the cart resolves to a covered rule, the
    order's shipping is **waived** (all-or-nothing at order level — order-flat shipping
    can't be partially attributed).

  **Rule precedence (`RuleFor`)**: a specific-country rule wins over the `*` default;
  no matching rule ⇒ normal tax + shipping. Rules are **advisory to tax/shipping only** —
  they never widen the ship-to allowlist; a destination must still pass the allowlist
  guard first.

- **Mandatory-rules feature switch.** A tenant switch **"Require per-country ship
  rules on products"** (`TenantCatalogSettings.RequireProductShipRules`) makes at least
  one rule **mandatory** at product create/update. When ON, a product write with no
  rules returns **400** (`ValidationProblem`, key `ShipRules`); with a rule it saves
  normally. Toggle it on the **Catalog** editor (`Components/Pages/Catalog.razor`), which
  also edits the per-product rule rows (country `<select>` incl. "All countries" `*`,
  the two checkboxes, add/remove).

**Operator flow**: Admin → Catalog → toggle *Require per-country ship rules* → new
product with no rule ⇒ save blocked → add a `*` rule with `ChargeDestinationTax=false`
⇒ saves → that product at storefront checkout shows a **0 tax** line for the destination.
The money math stays integer-minor-unit and trial-balanced (the payment intent total is
unchanged; only the tax/shipping **inputs** are recomputed).

**Endpoints / contracts** (see `docs/api/api_contracts_index.md`):
`GET/PUT /api/catalog/admin/settings` (`CatalogSettingsResponse/Request`,
`{ tenantId, requireProductShipRules }`); product writes accept a trailing
`shipRules: [{ countryCode, chargeDestinationTax, shippingCovered }]`; the rules ride
`ProductUpserted.ShipRules` (optional/back-compatible — null = a publisher predating the
field, treated as "no overrides") into Ordering's `ProductCopy.ShipRules`.

---

## 1. Login — `/login`

File: `Components/Pages/Login.razor`; handler `Services/LoginEndpoints.cs`.
Uses the `EmptyLayout` (no nav). Login is a plain HTML form POST with an
antiforgery token.

Steps:

1. Go to `http://localhost:5200`. Unauthenticated requests redirect to `/login`.
2. Enter the seeded dev admin credentials:
   - **Email:** `admin@3commerce.local`
   - **Password:** `dev-admin-password-1`
   - **Authenticator code** — only needed when MFA is enabled on the account
     (enroll on the **Security** page); recovery codes work here too. Leave empty
     otherwise.
3. Click **Sign in** → posts to `/auth/login`.

What `/auth/login` does:

1. Reads `email`/`password` from the form and `POST`s `/api/identity/login`
   through the gateway.
2. Extracts the `3c_session` token from the gateway's `Set-Cookie`. If login
   failed or no token → redirect `/login?error=1`.
3. **Verifies the admin role** by probing an admin-only endpoint
   (`GET /api/payments/admin/xero/sync-runs`) with that session cookie. If the
   probe is not successful → redirect `/login?error=2` (not an admin).
4. On success it signs the operator into the **local** cookie with claims
   `Name=<email>`, `Role=admin`, and the `3c_session` token, then redirects to `/`.

On error the login page shows: "Invalid credentials or not an admin account."
**Log out** (the button in the main nav) posts to `/auth/logout`, signs out of the
local cookie, and returns to `/login`.

---

## 2. Dashboard — `/`

File: `Components/Pages/Home.razor`. `[Authorize(Roles = "admin")]`. A landing page:
"Welcome to the 3commerce operator console. Use the navigation to manage orders,
RMAs, the ledger, and Xero sync." The left nav (`MainLayout.razor`) links to
Dashboard, Catalog, Offers & pricing, **Promotions**, Orders, RMA queue, Tickets,
Reviews, Ledger, Financials, Currencies, Xero sync, Xero mappings, Imports,
Roles & permissions, Operator users, Entities & suppliers, Suppliers, Commerce ops,
Carriers, Product types, Payment accounts, Subscriptions, Supplier payouts,
Notifications, Mission control, Security, plus **Log out**.

---

## 3. Orders — `/orders`

File: `Components/Pages/Orders.razor`. Lists orders from
`GET /api/ordering/admin/orders` with **Order**, **Status**, **Total**, **Placed**,
and actions. Operators can cancel unpaid/pending orders via
`POST /api/ordering/admin/orders/<id>/cancel`; confirmed orders show a **Refund**
action (first click asks "Confirm?", second click fires) that `POST`s
`/api/payments/admin/refunds` with the full order total and a **deterministic
`Idempotency-Key: refund-<orderId>`** — a retried refund of the same order is
idempotent, and the endpoint requires the key. The refund reverses the ledger via
the single refund path; the order's own status stays **Confirmed** (money truth
lives in the ledger). Success/error banners are set after the reload so they
survive the refresh.

---

## 4. RMA queue — `/rmas` (operator approve → refund)

File: `Components/Pages/RmaQueue.razor`. `InteractiveServer` render mode. This is
the key operator money flow.

An admin can also **open** an RMA/refund via `POST /api/support/admin/rmas`. Passing
`lines` (product + quantity) refunds just those lines — a **per-line partial refund**
computed from the order snapshot's line prices, each capped at the still-refundable
quantity — matching the customer's self-service partial-return flow; an empty selection
refunds the whole remaining order. Payments prorates tax + shipping on the amount, so
partial refunds stay ledger-accurate.

On load it calls `GatewayClient.GetListAsync(...)` →
`GET /api/support/admin/rmas` and renders a table: **Order**, **Amount**
(`AmountMinor / 100`), **State**, **Reason**, and actions.

### Approve → refund

1. Open `/rmas`. Find the row for the customer's order — state **Requested**.
2. Click **Approve & refund** (refund now, no physical return) or
   **Approve (require return)** (refund only after the item comes back).
   All buttons are disabled while the call runs.
3. The page `POST`s
   `/api/support/admin/rmas/<id>/approve` with body `{ requireReturn: true|false }`
   and an `Idempotency-Key: approve-<id>` header.
4. This triggers the refund saga on the backend:
   **RefundRequested → refund executes → RefundIssued**. The refund reverses the
   original sale in the **double-entry ledger**, keeping the trial balance at zero
   (the same single refund path used everywhere — ADR-0018).
5. After the call the table refreshes; when the saga has applied the transition the
   row's state becomes **RefundIssued** (or **AwaitingReturn** on the require-return
   path, which then offers **Mark return received** → `POST …/return-received` to
   release the refund).

### Saga lag — why a row shows "Updating…"

RMA endpoints return **202 Accepted** and the saga applies the state transition
**asynchronously**, so the read model can briefly lag the action (a second click
used to land a 409 like `"RMA is 'RefundPending', not awaiting a return."`). After
an accepted action the page therefore suppresses that row's buttons — it shows
**Updating… \[Refresh\]** — until a reload observes a *different* state. On failure
the server's own message is surfaced and the queue refreshes so the row shows its
true state.

### Deny

Click **Deny** on a `Requested` row → `POST /api/support/admin/rmas/<id>/deny`
(no body, `Idempotency-Key: deny-<id>`), then refresh.

> The refund completion is visible in the **Ledger** screen as a balanced "Refund"
> reversal entry. The E2E test (`e2e-admin/admin.spec.ts`) drives exactly this
> flow and asserts `RefundIssued` plus the ledger reversal.

---

## 5. Ledger — `/ledger`

File: `Components/Pages/Ledger.razor`. Calls
`GET /api/payments/admin/ledger/entries`. Read-only view of the append-only
double-entry ledger (the source of truth for all money facts). Balances are grouped
per currency with a trial-balance (Σ debits = Σ credits) check **per currency**.

**Journal-entries filters.** Above the entries a filter bar narrows the feed by
**Start date**, **End date**, **Storefront**, and **Currency** (**Apply** re-fetches,
**Clear** resets). Filters are applied **server-side** — before the 200-row cap, so
they span the whole ledger: currency matches the entry currency, storefront is matched
via the store token in the line account codes (`store-<id>`), and the date range is an
inclusive day range on `CreatedAt`.

Each row shows the full **Date/time** (`yyyy-MM-dd HH:mm:ss`), **Description**,
**Reference**, **Currency**, and a colour-coded **Amount** that expands to the per-line
debit/credit breakdown. Amounts honour **each currency's decimals** (JPY 0, most 2,
KWD 3) — not a fixed `÷100` (see [Currencies](./currencies.md)). A confirmed sale posts
a balanced entry; an approved refund a balanced reversal.

The **Amount** column is colour-coded by direction: green = money in (a sale), red = money out
(a supplier/carrier accrual, a write-off, or a chargeback), amber = a refund. Cost accruals
(COGS, carrier cost) and inventory write-offs read red; a Restock COGS reversal reads green.

---

## 5b. Financials — `/financials`

File: `Components/Pages/Financials.razor`. Reads the ledger balances
(`GET /api/payments/admin/ledger/balances`) plus the storefront list, and presents money **per
currency** and **per storefront** — there is deliberately **no cross-currency total** (minor units
aren't comparable without an FX feed; ADR-0040/0041).

- **Per-currency P&L** (one section per AUD/EUR/USD): Revenue, Shipping income, Refunds, processing
  Fees, **Chargebacks**, **COGS**, **Carrier shipping cost**, **Write-offs**, and Net result. Each
  is the sum of ledger lines *in that currency*.
- **By-storefront table**: each store's Gross / Net revenue / Shipping / Tax / **COGS** / **Margin**
  (contribution margin = net revenue + shipping − COGS − carrier cost − write-offs), plus two
  *estimated* columns (italic/amber): **Est. overheads** and **Est. net margin**, driven by the
  store's cost-assumption rates. The estimated columns are assumptions, **not** ledger postings.
- **Reconciliation** (ADR-0041): for any metric in a currency, Σ(each store's account) + (shared /
  unattributed) = the per-currency P&L value. "EUR-storefront COGS" and "EUR-currency COGS" coincide
  only when a single store in that currency accrued it; they diverge legitimately with multiple
  stores per currency or cross-currency relabels.

**Chargebacks / disputes.** Payments tracks the **full dispute lifecycle** from the provider's
`charge.dispute.*` webhooks (Stripe/Polar): when funds are withdrawn the sale is reversed through the
store's own accounts and the provider's dispute fee is booked to `expense.{provider}_chargeback_fees`;
the payment moves to **Disputed** with a **dispute sub-status** field (created / under-review / funds
withdrawn / funds reinstated / won / lost) surfaced alongside it. If the dispute is **won** (funds
reinstated) the reversal is itself reversed and the payment returns to **Succeeded**; if it is **lost**
the payment becomes **Chargeback**, a **void payment record** is created, and the order keeps its red
**Disputed** badge on `/orders` and in the shopper's order history. Simulate the stages in dev via
`POST /api/payments/dev/simulate-chargeback/{intentId}?outcome=open|won|reinstated|lost`.

**Cost assumptions.** On `/commerce-ops`, open a storefront's **Manage** form to set five basis-point
overhead rates (packaging, labour, marketing, insurance, buffer). They only feed the estimated-margin
columns above — they never post to the ledger.

---

## 6. Xero sync — `/xero`

File: `Components/Pages/XeroSync.razor`. `InteractiveServer`. Calls
`GET /api/payments/admin/xero/sync-runs` to list prior runs (**Reference**,
**Status**, **Xero journal** id).

Steps:

1. Click **Post yesterday's summary**.
2. The page computes yesterday's date (`UTC - 1 day`, `yyyy-MM-dd`) and `POST`s
   `/api/payments/admin/xero/sync/<date>`, then refreshes the table.
3. A successful run appears with **Status = Posted** and a journal id.

> In dev there is **no live Xero**. The backend uses a `LoggingXeroClient`, so the
> "ManualJournal" is logged rather than posted to a real Xero org (ADR-0017). The
> journal is balanced and nets to zero (asserted by the Xero journal-builder unit
> test).

---

## 7. Imports — `/imports`

File: `Components/Pages/Imports.razor`. `InteractiveServer`. Calls
`GET /api/catalog/admin/import-runs` to list runs (**Importer**, **Read**,
**Accepted**, **Rejected**).

Steps:

1. Click **Run sample importer**.
2. The page `POST`s `/api/catalog/admin/import-runs`, then refreshes the table.
3. A run appears with rows read / accepted / rejected. The default sample importer
   targets **~10,500 rows** (~10,417 accepted / ~83 rejected); this is the seed step
   that populates the catalog so the storefront has products to browse.

> The row count is configurable via **`Importer:TargetRows`** (read by
> `SampleDataImporter`, default `10_500`); CI lowers it (e.g. `400`) to keep the
> projection load light. See [Deployment](./deployment.md).

---

## 8. Carriers — `/carriers`

File: `Components/Pages/Carriers.razor`. `[Authorize(Roles = "admin")]`. A thin operator screen over the Fulfillment
carrier API (`/api/fulfillment/admin/carriers`). It manages **who ships your orders** and the account credentials each
storefront uses.

**What a carrier row means.** A carrier is a shipping company (Australia Post, DHL, FedEx, UPS, StarTrack, Pack & Send,
or the keyless `Fake` for dev). A row is one *account* with that carrier, and it always belongs to a **specific
storefront** — each storefront keeps its own independent carrier accounts. There is **no tenant-level carrier**
(ADR-0043): a storefront resolves its own active default carrier, or none.

1. Enter the **Tenant ID** and click **Load** to list the tenant's carriers with their storefront, status, default (★)
   and whether a credential is set.
2. **Add a carrier**: pick the carrier, the **storefront** it belongs to (required), and an optional **credential
   reference**. It starts as *Draft*.
3. Run the lifecycle from the row: **Activate** → **Suspend** (pause) → **Disable** (permanent). **Make default** marks
   the single default for that storefront.
4. **Credential** sets or replaces the secret-store reference for the account.

> **Rules.** A carrier must be scoped to a storefront. A real carrier needs a credential reference *before* it can
> activate; `Fake` is keyless. Only an *active* carrier can become the default, and there is exactly one default per
> storefront. The row stores a **reference** (e.g. `carrier/auspost/store-1`) — never the API secret itself, which lives
> in the secret store.

**Dependency — duplication.** When a storefront is duplicated (Commerce ops → Duplicate), its carrier accounts are
**cloned** to the new storefront automatically: Catalog publishes `StorefrontDuplicated` and Fulfillment's consumer
copies the rows (config + credential reference + status + default). The copy remembers its source: **Manage** on it
shows "Duplicated from: <source>" (a link to the source; its id when the source is archived) — read-only, recorded at
duplication (`duplicatedFromStorefrontId`); copies made before that link existed show nothing.

**Dependency — go-live gate (ADR-0043).** A storefront that lists a published *physical* product can't be
**activated** until it has at least one active carrier. Fulfillment publishes the storefront's carrier readiness to
Catalog, which enforces it on activation (see Commerce ops above). The same gate requires an active payment account.

---

## 9. Product types — `/product-types`

File: `Components/Pages/ProductTypes.razor`. `[Authorize(Roles = "admin")]`. Uses the Catalog policy API
(`/api/catalog/admin/product-types`). This one screen answers a single question: **which kinds of product actually need
shipping and a carrier?**

1. Enter the **Tenant ID** and click **Load** — the six product types appear, each with a **Requires shipping**
   checkbox. Out of the box only **Physical** is ticked.
2. Tick or untick types (e.g. also mark **Bundle** if your bundles ship as a parcel), then **Save policy**.

The policy is a per-tenant rule and drives **two** downstream behaviours:

1. **Publishing.** A product whose type requires shipping cannot be published until *every visible variant* carries both
   the item and the package weight + dimensions (H×W×D) — carriers rate the parcel, so both are mandatory. A
   non-shippable type (e.g. Digital) has no such requirement.
2. **Checkout.** The shipping charge is applied only when the cart has a line whose product type requires shipping.
   Change the policy and the checkout gate follows — a Service line starts being charged shipping the moment you mark
   *Service* shippable.

> **Dependency — how the policy reaches checkout.** Ordering never queries Catalog at checkout; it keeps local read
> copies (ADR-0008). Saving the policy publishes `ProductTypeShippingPolicyChanged`, which Ordering projects into a
> `ProductTypeShippingPolicyCopy`; the line's product type rides on `OfferChanged` into the local `OfferCopy`.
> Checkout then asks the policy per line. Until a line's product type is known (a legacy offer copy) or a policy
> exists, it falls back to the fulfilment-type rule — so default behaviour is unchanged with zero configuration.

---

## Admin screen → gateway endpoint reference

| Screen | Read | Action |
|--------|------|--------|
| RMA queue | `GET /api/support/admin/rmas` | `POST /api/support/admin/rmas` (open an RMA/refund — optional `lines` for a **per-line partial** refund, else the whole order) · `POST /api/support/admin/rmas/<id>/approve` (`{requireReturn:bool}`) · `.../deny` · `.../return-received` |
| Ledger | `GET /api/payments/admin/ledger/entries` (filters: `?start&end&storefrontId&currency`) · `.../balances` | — |
| Financials | `GET /api/payments/admin/ledger/balances` · `GET /api/catalog/admin/storefronts?tenantId=...` | — (read-only; dev: `POST /api/payments/dev/simulate-chargeback/{intentId}`) |
| Commerce-ops | `GET /api/catalog/admin/storefronts?tenantId=...` | `POST .../{id}/duplicate` (`{name}`) · `PUT .../{id}` (theme + `costAssumptions` bps + `discountBasisPoints` 0–10000, the storefront-wide items discount) |
| Promotions | `GET /api/catalog/admin/promotions?tenantId=...[&storefrontId=...]` · `GET /api/ordering/admin/promotion-redemptions?tenantId=...` (usage merged into the Redemptions column) · `GET /api/catalog/admin/products?pageSize=200` (product picker) | `POST /api/catalog/admin/promotions` · `PUT .../{id}` (`applyScope` / `applyCode` / `applyUsageLimits` opt-ins) |
| Reviews | `GET /api/catalog/admin/reviews` | `DELETE /api/catalog/admin/reviews/{id}` (removing a review/comment cascades its replies) |
| Xero sync | `GET /api/payments/admin/xero/sync-runs` | `POST /api/payments/admin/xero/sync/<date>` |
| Xero mappings | `GET /api/payments/admin/xero/mappings?tenantId=...` | `POST/PUT/DELETE /api/payments/admin/xero/mappings[/{id}]` (numeric `scope` 1–5) |
| Imports | `GET /api/catalog/admin/import-runs` | `POST /api/catalog/admin/import-runs` |
| Offers & pricing | `GET /api/catalog/admin/offers?tenantId=...` | `POST/PUT /api/catalog/admin/offers[/{id}]` |
| Payment accounts | `GET /api/payments/admin/payment-accounts?tenantId=...` | `POST/PUT /api/payments/admin/payment-accounts[/{id}]` + `make-default` + lifecycle `submit/activate/suspend/archive` |
| Supplier payouts | `GET /api/payments/admin/supplier-payouts/bank-accounts|instructions?tenantId=...` | bank-account create/`PUT`/`approve/reject/archive`; instruction create/`PUT`/deactivate |
| Orders | `GET /api/ordering/admin/orders` | cancel unpaid orders; `POST /api/payments/admin/refunds` (`Idempotency-Key: refund-<orderId>`) |
| Security | `GET /api/identity/mfa/status|policy` · `GET /api/payments/admin/webhook-secrets` | MFA `enroll/begin` + `enroll/confirm` · `PUT /api/identity/mfa/policy` · webhook-secret `POST` + `POST …/{id}/deactivate` |
| Mission control | `GET /api/audit/admin/audit?tenantId=...` · `GET /api/workflow/admin/workflow/runs` · RabbitMQ mgmt API | — (read-only) |
| Login | — | `POST /auth/login` → gateway `POST /api/identity/login` (+ optional MFA code) + admin-probe |

Money-affecting POSTs send an `Idempotency-Key` header (Orders refund, RMA
approve/deny) so redeliveries are safe. Admin mutations across services emit audit
events that feed the Mission Control activity timeline.
