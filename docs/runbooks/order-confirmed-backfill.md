# Runbook — backfill orders that missed `OrderConfirmed` (ADR-0060)

**When:** an environment ran a build from before #288, where Fulfillment and Notifications competed on the
`order-confirmed` queue. Each confirmed order then reached only ONE of them: some were never fulfilled (no
shipment / hold / dropship forwarding, warehouse stock never consumed) and the rest never got their confirmation
email. Measured on the owner's dev DB (2026-10-08): 633 of 1,264 confirmed orders with a physical line had no
shipment or hold; 676 of 1,354 confirmed orders got the email.

**Tool:** [`tools/order-confirmed-backfill`](../../tools/order-confirmed-backfill/README.md) — selection logic, options
and the email-evidence rules are documented there. It reads Ordering, Fulfillment and the Notifications delivery
log, rebuilds each event with Ordering's own `OrderConfirmedFactory`, and **Sends** it to the one queue that missed
it (`queue:fulfillment-order-confirmed` / `queue:order-confirmed`) — never a Publish, so no other consumer gets a copy.

## 0. Preconditions

* The stack runs a build that contains #288 (consumer `FulfillmentOrderConfirmedConsumer` on
  `fulfillment-order-confirmed`), #290 (Fulfillment partitioned by order id) and this change (the Notifications
  worker records `Reference = order-confirmed:{orderId}` — migration `DeliveryReference`, applied on worker start).
  The tool checks both on the broker / database and refuses otherwise.
* Keep the data: bring the stack up WITHOUT `--fresh` (`scripts/dev-up.sh --with-frontends`).
* RabbitMQ management API reachable (`http://localhost:15672`, dev `guest/guest`).

```bash
dotnet build tools/order-confirmed-backfill
BIN=tools/order-confirmed-backfill/bin/Debug/net10.0/3commerce.Tools.OrderConfirmedBackfill.dll
```

## 1. Dry run — what is missing

```bash
dotnet $BIN --target both --dry-run
```

Read the report:

* `[fulfillment] MISSING (to send)` — eligible orders with a shippable line and no Shipment / HeldOrder.
* `[notifications]` evidence buckets. `Missing` is what will be emailed. If `Ambiguous` / `PredatesDeliveryLog` are
  large, the delivery log cannot say who already got an email — **stop and decide** (wider/narrower
  `--email-window`, judged by the printed lag p50/p95/max of certain matches; or accept duplicates with
  `--include-unproven-email`). Never guess.
* `skipped (Refunded|Delivered|Disputed)` — never sent.

Optional: `--list` prints every selected order (id, number, tenant — no email addresses); `--tenant <guid>` scopes.

## 2. Fulfillment

```bash
dotnet $BIN --target fulfillment --execute --limit 5   # canary: check the 5 got a shipment or hold
dotnet $BIN --target fulfillment --execute
# wait for queue:fulfillment-order-confirmed to drain (management UI → Queues), then:
dotnet $BIN --target fulfillment --dry-run              # expect MISSING 0
```

Each order either fulfils (warehouse stock consumed, dropship forwarded, shipments created) or — when stock is short
— gets an automatic Inventory hold and a captured `HeldOrder` (correct: it ships when the hold is released).
Verify (fulfillment_db):

```sql
-- no order+source has two shipments (the unique index makes this impossible; prove it)
SELECT "OrderId", "FulfillmentSource", count(*) FROM fulfillment."Shipments" GROUP BY 1, 2 HAVING count(*) > 1;
-- stock never negative
SELECT count(*) FROM fulfillment."InventoryItems" WHERE "QuantityOnHand" < 0 OR "QuantityReserved" < 0;
-- what the backfill held, and why (inventory shortage = expected)
SELECT h."Reason", count(*) FROM fulfillment."OrderHolds" h WHERE h."Status" = 'Active' GROUP BY 1;
-- nothing dead-lettered
-- management UI: queue fulfillment-order-confirmed_error must be absent or empty
```

## 3. Notifications

```bash
dotnet $BIN --target notifications --execute
# wait for queue:order-confirmed to drain, then:
dotnet $BIN --target notifications --dry-run            # expect SELECTED 0; the sent ones now EmailedByReference
```

Verify (notifications_db) — no order got a second referenced email:

```sql
SELECT "Reference", count(*) FROM notifications.deliveries
WHERE "Reference" LIKE 'order-confirmed:%' AND "Status" = 1 GROUP BY 1 HAVING count(*) > 1;
```

## 4. Ledger

The backfill posts nothing itself. COGS accrual (`OrderCostsRecognized`) was published by Ordering at confirmation
and never depended on the split queue; `ShipmentCreated` has no ledger consumer. Confirm the books are untouched
and still balanced (payments_db):

```sql
SELECT sum("DebitMinor") - sum("CreditMinor") AS trial_balance FROM payments."JournalLines";      -- 0
SELECT count(*) FROM payments."JournalLines" WHERE "Currency" IS NULL OR "Currency" = '';          -- 0
```

## Dev run, 2026-10-08 (owner's DB)

| | Before | Sent | After |
|---|---|---|---|
| Fulfillment-missing (of 1,382 shippable confirmed) | 656 | 5 (canary) + 651 | 0 — +624 orders shipped, +32 held for stock (automatic Inventory hold) |
| Confirmation emails (delivery log) | 795 · Missing 701 · Ambiguous 3 | 701 | 1,496 · Missing 0 (701 EmailedByReference) |
| Duplicate shipments / negative stock / duplicate emails | 0 / 0 / 0 | | 0 / 0 / 0 |
| Ledger lines / trial balance | 14,460 / 0 | | 14,460 / 0 |

The certain email matches lagged p50 16 ms, p95 27 ms, max 299 ms, which set the 1 s default window (10 s left 605
orders Ambiguous). Fulfillment-missing ∩ email-missing was empty: every pre-fix order had reached exactly one
consumer. The RabbitMQ management `messages` count lags by a few seconds — wait until it reads 0 three times in a
row before the verifying dry run.

## Re-running

Safe at any time: Fulfillment is selected from its own Shipment / HeldOrder records and the email side from the
delivery log, whose new rows name their order. The preflight refuses while either queue still holds messages, so an
event in flight is never re-selected. Each send has a deterministic message id per (target, order).

## Storefront duplications (`storefront-duplicated` command)

`StorefrontDuplicated` had the same split: until #288 Payments' `StorefrontDuplicatedConsumer` (copies the source's
payment accounts) and Fulfillment's carrier-copy consumer shared `storefront-duplicated`, so a duplicate got its
payment accounts OR its carrier integrations, never both. The same tool repairs it with a second command that
**Sends** a rebuilt event only to the queue whose copy is missing — `queue:storefront-duplicated` (Payments) or
`queue:fulfillment-storefront-duplicated` (Fulfillment). Both consumers copy the source's CURRENT rows and no-op when
the duplicate already has any row on their side, so nothing on a duplicate is ever overwritten.

**Copies made since 2026-10-08 record their source.** Catalog's duplicate endpoint stores it on the copy
(`catalog."Storefronts"."DuplicatedFromStorefrontId"`, shown in Admin → Commerce ops → Manage as "Duplicated from").
For those the tool uses the link and nothing else (`evidence=link`, one candidate); a link to a storefront the tenant
does not have is `Undetermined (NoCandidate)`, never a guess.

```sql
-- which copies carry the link (null = not a copy, or a copy made before the link existed)
SELECT "Id", "Name", "DuplicatedFromStorefrontId", "CreatedAt" FROM catalog."Storefronts"
WHERE "DuplicatedFromStorefrontId" IS NOT NULL ORDER BY "CreatedAt";
```

**Older copies have no durable source↔copy record** — the column is null for them and is deliberately NOT backfilled
(the evidence below is all anyone has; writing an inferred value into a column that otherwise means "certain" would
blur the two). The `catalog.storefront.duplicate` audit entry (Audit service, `audit."AuditEntries"`) names only the
copy and the name it was given. For these the tool links a duplicate to its source from what the duplication left
behind, and sends only when that is unambiguous:

* **Lineage** — `ProductPublication.PublishedAt` is set once and copied verbatim; the clone's publications are created
  at the clone's own `CreatedAt`. The source's (product, published-at) pairs as of that instant EQUAL the clone's
  copied pairs, and no other storefront can share such a pair. With nothing published to go by, only the admin default
  name `"X (copy)"` (the audit summary) links to the storefront named X.
* **The half that did copy** — rows on the duplicate created within `--clone-window` (default 600 s) of it are the copy
  that ran; a candidate source must have held the same providers / carriers just before.
* **Agreement** — a side is sent only when every remaining candidate (e.g. the source and earlier identical copies)
  held rows on it when the duplicate was made AND would copy the same rows. None held any → `SourceEmpty` (nothing was
  lost). Otherwise `Undetermined` — reported, never sent. Copies are decided oldest first and a copy being backfilled
  in the same run counts as holding what it receives, so a chain of split copies resolves in one run.

```bash
dotnet $BIN storefront-duplicated --target both --dry-run --list   # verdict per duplicate: complete / missing / undetermined
dotnet $BIN storefront-duplicated --target both --execute --limit 2 # canary (≤2 per target, oldest first)
dotnet $BIN storefront-duplicated --target both --execute
dotnet $BIN storefront-duplicated --target both --dry-run           # after the queues drain: 0 MISSING on both
```

Same preflight as the order backfill (queue exists, only `3commerce.Payments.Api` / `3commerce.Fulfillment.Api`
consumes it, queue empty), deterministic message id per (target, duplicate) and the `3c-backfill` header. The event's
`Name` is the audit summary (the name the live event carried); its `SourceStorefrontId` is the oldest agreeing
candidate that holds the rows — the consumers only read rows from it. Archived duplicates are skipped.

Verify afterwards: every duplicate selected now has rows on both sides, with the same copy fields (name, provider,
mode, state, default, external ref / carrier, credential ref, status, default) as its source, and no duplicate rows;
rows that existed before the run are unchanged (compare `Id`/`UpdatedAt` before and after).

### Dev run, 2026-10-08 (owner's DB)

12 duplicated storefronts (audit), all copies of "Demo AU Store": the 6 `queuefix-pre-*` made before #288 had split
3 / 3 (carriers only / payment accounts only), the 6 `queuefix-post-*` were complete.

| | Dry run | Sent | After |
|---|---|---|---|
| Duplicates complete / missing payments / missing carriers / undetermined | 6 / 3 / 3 / 0 | canary 1 + 1, then 2 + 2 | 12 / 0 / 0 / 0 |
| Payment accounts (rows) | 428 | | 500 (+72 = 3 × 24) |
| Carrier integrations (rows) | 258 | | 327 (+69 = 3 × 23) |
| Pre-existing rows changed / new rows outside the 6 targets / `_error` messages | | | 0 / 0 / 0 |

Every link was by copied publications (+ the copied half), one candidate for the oldest copy and up to 3 (the source +
earlier identical copies, all agreeing) for later ones. The source had gained 2 payment accounts and 2 carriers since
the duplications (dev seed re-runs), so backfilled copies hold the source's CURRENT 24 / 23 rows while the copies whose
own copy ran hold 22 / 21 — the consumers always copy the source as it is when they run.

**Gotcha found on the canary:** a copy backfilled by an earlier run holds rows created long after its siblings were
made, so it first looked like a candidate that "had nothing" and the next run reported the rest as
`CandidatesDisagree` (refused, nothing sent). The planner now counts a side filled after the copy window with exactly
what the agreeing sources hold as held since creation (unit test
`A_canary_run_does_not_stall_the_rest_and_the_source_gaining_rows_later_is_copied_as_it_is_now`).

## Legacy multi-unit subscriptions (`subscription-quantity` command)

Subscriptions set up before 2026-10-27 from a recurring line of quantity > 1 renew at ONE unit's price less the whole
line's renewal discount (ADR-0057 amendment). Payments must run the build that carries `Subscription.Quantity`
(migration `SubscriptionQuantity`) and `CorrectLegacyQuantity`.

**Precondition: run this before live customers exist** (owner decision 2026-10-27). The correction raises the next
renewal of every selected subscription and sends the customer nothing; production is in Stripe test mode with no real
customers today. With live customers, send them a notice of the new renewal amount first.

```bash
dotnet $BIN subscription-quantity --dry-run --list      # verdicts; UnexpectedPrice rows are always listed — review them by hand
dotnet $BIN subscription-quantity --execute --limit 5   # canary
# wait for queue:subscription-requested to drain, then check the canaries:
#   SELECT "Id","Quantity","PriceMinor" FROM payments."Subscriptions" WHERE "Quantity" > 1 ORDER BY "UpdatedAt" DESC LIMIT 5;
dotnet $BIN subscription-quantity --execute
dotnet $BIN subscription-quantity --dry-run             # expect TO CORRECT = 0
```

Each correction logs `re-priced for {Quantity} units` in `.run/payments.log` / the Payments container log. The
customer's NEXT renewal charges the corrected amount (a period already attempted keeps its pinned amount).

## Payment vaults without an email (`payment-customer-email` command)

`payment_customer_email_backfill`. Since #332 a usage auto top-up charges the member's default saved card, found by
tenant + the vault's email; vaults opened before #332 have none until the member next opens their saved cards, so
their top-ups are skipped and the "add a card" email cannot reach them. Payments must run the build that carries
`PaymentCustomerEmailConsumer` (queue `payment-customer-email`); the tool also needs `ConnectionStrings:Identity`
(read-only, per tenant in its RLS scope).

```bash
dotnet $BIN payment-customer-email --dry-run --list      # verdicts: Missing / Recorded / Differs / NoAccount (ids only)
dotnet $BIN payment-customer-email --execute --limit 5   # canary
# wait for queue:payment-customer-email to drain; a --dry-run then shows MISSING down by the canaries' vaults
# (check the tool's counts, not the table: it is FORCE RLS, and an email must not land in a ticket)
dotnet $BIN payment-customer-email --execute
dotnet $BIN payment-customer-email --dry-run             # expect MISSING = 0
```

Each command logs `Payment customer email backfill for user {UserId} in tenant {TenantId}: {Outcome}` in
`.run/payments.log` / the Payments container log (`Recorded`, `RecordedAndReady` when `CustomerPaymentMethodReady`
was published so paused top-ups resume, `AlreadyKnown`, `NoVault`). `Differs` and `NoAccount` vaults are reported and
never sent: a known email is never overwritten, and the member's next saved-cards visit records the current one.

## Support order copies without an owner (`support-order-owner` command)

`support_order_ownership` (ADR-0018 amendment 2026-11-27). Support's customer endpoints for an order (refundable
lines, RMA request, the order's tickets/RMAs, attachments) now require the caller to be the order's owner, read from
`support."OrderSnapshots"."UserId"`. Snapshots projected before `OrderConfirmed.UserId` existed have none and answer
404 — the storefront's "Request a refund" page shows nothing for those orders until this runs. Support must run the
build with migration `SnapshotOrderOwner` (it migrates on start) and the fill-missing-owner consumer; Ordering is read
only; the tool needs `ConnectionStrings:Support`.

```bash
dotnet $BIN support-order-owner --dry-run --list      # verdicts: Missing / Guest / NoOrder (ids only)
dotnet $BIN support-order-owner --execute --limit 5   # canary
# wait for queue:order-snapshot to drain, then check the canaries:
#   SELECT count(*) FILTER (WHERE "UserId" IS NULL) AS ownerless, count(*) AS total FROM support."OrderSnapshots";
dotnet $BIN support-order-owner --execute
dotnet $BIN support-order-owner --dry-run             # expect MISSING owner = 0 (Guest / NoOrder remain, by design)
```

**Tenant (audit D3, ADR-0093).** The same command also fills `support."OrderSnapshots"."TenantId"` (migration
`SnapshotOrderTenant`) — the tenant that binds the admin RMA queue and rides on an RMA refund's
`RefundRequested.TenantId`. A tenantless snapshot is sent even for a guest order (the message id is `v2`, so orders
whose owner was filled before are not dropped by Support's inbox). Until filled, the order counts as the host default
tenant's. Check: `SELECT count(*) FILTER (WHERE "TenantId" IS NULL) FROM support."OrderSnapshots";` → 0 after the run
(barring `NoOrder`).

`Guest` orders stay ownerless on purpose: a guest has no session to prove ownership, so their refunds go through an
operator (`POST /admin/rmas`). Verify the fix live by signing in as the owner and opening `/orders/<id>/support`
(lines listed), and by calling `GET /api/support/orders/<id>/lines` through the gateway as another customer (404).
