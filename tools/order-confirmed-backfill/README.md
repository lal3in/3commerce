# order-confirmed-backfill

> Five commands: the default re-delivers `OrderConfirmed`; [`storefront-duplicated`](#storefront-duplicated--the-split-storefront-copies) re-delivers `StorefrontDuplicated`; [`subscription-quantity`](#subscription-quantity--re-price-legacy-multi-unit-subscriptions) re-sends `SubscriptionRequested` to re-price legacy multi-unit subscriptions; [`payment-customer-email`](#payment-customer-email--give-old-payment-vaults-their-members-email) sends `RecordPaymentCustomerEmail` so payment vaults opened before #332 learn their member's email; [`support-order-owner`](#support-order-owner--give-supports-old-order-copies-their-owner) re-sends `OrderConfirmed` to Support so order copies projected before it carried `UserId` learn their owner.

Operator tool for [ADR-0060](../../docs/adr/0060-unique-receive-endpoint-per-service.md). Until #288, Fulfillment's
and Notifications' `OrderConfirmedConsumer`s shared the `order-confirmed` queue, so every `OrderConfirmed` reached
only one of them. This tool finds the confirmed orders each side missed and **sends** (never publishes) a rebuilt
`OrderConfirmed` straight to the queue that missed it:

| Target | Queue | Selected when |
|---|---|---|
| `fulfillment` | `queue:fulfillment-order-confirmed` | order is `Confirmed`, not disputed, has a line Fulfillment ships (`FulfilmentType.RequiresShipping()`: Warehouse, Dropship, Unassigned), and Fulfillment has **no `Shipment` and no `HeldOrder`** for it — the two records `FulfillmentOrderConfirmedConsumer` checks before acting |
| `notifications` | `queue:order-confirmed` | order is `Confirmed`, not disputed, and the delivery log **proves** no confirmation email went out (`Missing`) |

Refunded, Delivered and Disputed orders are reported and never sent. The event is rebuilt from Ordering's order by
`OrderConfirmedFactory` — the same mapping `OrderStatusConsumer` publishes with. A `Send` to one queue reaches
only that queue's consumer: no customer is emailed twice by a fulfilment backfill and nothing is fulfilled twice by
an email backfill. Fulfillment is idempotent by order anyway (partitioned by order id since #290).

Full procedure, verification queries and expected results: [docs/runbooks/order-confirmed-backfill.md](../../docs/runbooks/order-confirmed-backfill.md).

## Usage

```bash
dotnet build tools/order-confirmed-backfill
BIN=tools/order-confirmed-backfill/bin/Debug/net10.0/3commerce.Tools.OrderConfirmedBackfill.dll

dotnet $BIN --target both --dry-run                    # counts per target, sends nothing
dotnet $BIN --target both --dry-run --list             # + every selected order (id, number, tenant — no emails)
dotnet $BIN --target fulfillment --execute --limit 5   # canary
dotnet $BIN --target fulfillment --execute
dotnet $BIN --target notifications --execute
dotnet $BIN --target both --dry-run                    # after the queues drain: 0 to send on both
```

| Option | |
|---|---|
| `--target fulfillment\|notifications\|both` | required |
| `--dry-run` / `--execute` | exactly one is required — sending is never the default |
| `--tenant <guid>` | restrict the SENDS to a tenant (repeatable). Email evidence is still matched over all tenants |
| `--limit <n>` | send at most n per target, oldest first |
| `--list` | print every selected order |
| `--email-window <s>` / `--email-skew <s>` / `--email-orphan-reach <min>` | legacy time-match tuning (defaults 1 / 1 / 30) |
| `--include-unproven-email` | also email `Ambiguous` + `PredatesDeliveryLog` orders — **will** re-email some customers |
| `--skip-preflight` | skip the RabbitMQ management checks (not advised) |

Exit codes: `0` ok · `1` error · `2` usage · `3` refused (precondition or broker preflight).

Connections: `backfill.settings.json` (local dev defaults) overridden by `BACKFILL_`-prefixed environment variables,
e.g. `BACKFILL_ConnectionStrings__Ordering=…`, `BACKFILL_RabbitMqManagement__Url=…`. Only host/port/database/user
are printed — never a password, never an email address.

## How "already emailed" is decided

The Notifications delivery log (`notifications.deliveries`) records recipient, subject, status and time. Since this
change the worker also records **`Reference = order-confirmed:{orderId}`** (migration `DeliveryReference`), so:

* `EmailedByReference` — a Sent row names the order. Exact. Every email the backfill causes is recorded this way,
  which is what makes a re-run select only what is still missing.
* Older rows have no reference and are matched by **recipient + time**: a Sent row to the order's address stamped
  `[confirmedAt − skew, confirmedAt + window]` may be that order's. Per address, only certain conclusions are drawn,
  repeatedly: a row with exactly one open candidate order is that order's (`EmailedByTimeMatch`); an order with no
  open candidate row never got one (`Missing`). The rest is `Ambiguous` (k emails for n > k orders, unknown which).
* A row no order can explain (an email sent later than the window — the worker was down) makes every `Missing`
  order of that address confirmed up to `--email-orphan-reach` before it `Ambiguous`.
* Orders confirmed before the log's first row are `PredatesDeliveryLog` — there is no evidence either way.

Only `Missing` is emailed by default. The dry run prints the bucket counts, the number of unexplained rows and the
lag distribution of the certain matches (p50/p95/max) to judge the window by.

## Preflight (before any send)

Via the RabbitMQ management API: the target queue exists, **every consumer on it is the target's own process**
(`3commerce.Fulfillment.Api` / `3commerce.Workers.Notifications` — so the fix is live and no competing consumer is
left), and the queue holds **no messages** (a previous run has drained; a re-run never re-selects orders whose
event is merely in flight). For `notifications`, the worker must have applied `DeliveryReference` (it migrates on
start) — otherwise the tool refuses, because without references a re-run could not see what it already sent.

Each send carries a deterministic message id per (target, order) and a `3c-backfill` header.

## `storefront-duplicated` — the split storefront copies

The same tool repairs the other half of ADR-0060: until #288 Payments (`StorefrontDuplicatedConsumer`, copies payment
accounts) and Fulfillment (`FulfillmentStorefrontDuplicatedConsumer`, copies carrier integrations) shared the
`storefront-duplicated` queue, so each duplicated storefront got only one of the two copies.

```bash
dotnet $BIN storefront-duplicated --target both --dry-run --list     # verdict per duplicated storefront
dotnet $BIN storefront-duplicated --target both --execute --limit 2  # canary
dotnet $BIN storefront-duplicated --target both --execute
dotnet $BIN storefront-duplicated --target both --dry-run             # after the queues drain: 0 MISSING
```

| Target | Queue | Selected when (per duplicated storefront) |
|---|---|---|
| `payments` | `queue:storefront-duplicated` | the duplicate has **no** payment account, and every candidate source had accounts when the duplicate was made and would copy the same ones |
| `fulfillment` | `queue:fulfillment-storefront-duplicated` | the same for carrier integrations |

Options: `--target payments|fulfillment|both`, `--dry-run|--execute` (one required), `--tenant <guid>` (repeatable),
`--limit <n>` (per target, oldest first), `--list`, `--clone-window <s>` (default 600), `--skip-preflight`. Extra
connections: `Catalog`, `Audit`, `Payments` (plus the existing `Fulfillment`, `RabbitMq`).

Duplicated storefronts are the `catalog.storefront.duplicate` entries of the Audit service plus any storefront Catalog
proves is a copy (it carries a `DuplicatedFromStorefrontId`, or holds a publication first published before the
storefront existed).

**The recorded link, when present.** Since `storefront_duplicated_from_2026_10_08` Catalog stores the source on every
copy its duplicate endpoint makes (`Storefront.DuplicatedFromStorefrontId`). A duplicate carrying it has exactly that
one candidate (evidence `link`); the inference below is skipped and only the agreement rule's "did the source hold rows
when the copy was made" applies. A link naming a storefront the tenant does not have is `Undetermined (NoCandidate)` —
never a fallback guess.

**Older copies have it null** — they were NOT backfilled with a link (Catalog cannot know their source either), so for
them the source is inferred conservatively (`Storefronts/StorefrontBackfillPlanner.cs`):

1. **Lineage** — candidates are older storefronts of the tenant whose (product, `PublishedAt`) pairs at the duplicate's
   creation equal the duplicate's copied publications (`PublishedAt` is set once and copied verbatim, so only a
   duplication can share a pair). Nothing published → only a duplicate named `"X (copy)"` links to the storefront X.
2. **Copied half** — rows on the duplicate created within the clone window are the copy that ran; a candidate must have
   held the same providers / carriers just before.
3. **Name** — several candidates and a `"X (copy)"` name → the one named X.
4. **Agreement** — a side is `Missing` (sent) only if every candidate held rows on it at the time and all would copy the
   same rows; none held any → `SourceEmpty`; otherwise `Undetermined` (reported, never sent). A side on which the
   duplicate has ANY row is `Present` and never sent — owner edits are never overwritten (the consumers no-op there
   anyway). Archived or vanished duplicates are skipped.

The rebuilt event carries the audit summary as `Name` (what the live event carried) and the oldest agreeing candidate
that holds the rows as `SourceStorefrontId` — the consumers only read the rows to copy from it, so any agreeing
candidate yields the same copy. Same broker preflight (expected consumers `3commerce.Payments.Api` /
`3commerce.Fulfillment.Api`), deterministic message id per (target, duplicate), `3c-backfill` header.

## `subscription-quantity` — re-price legacy multi-unit subscriptions

Owner decision 2026-10-27 ([ADR-0057 amendment](../../docs/adr/0057-subscription-renewal-price-and-introductory-promotions.md),
`subscription_quantity_backfill`). Before quantity was carried, a recurring line of quantity *n* set up its subscription
as **one** unit at `unit − the line's renewal discount` — so it renews under-billed. Since the fix a renewal is
`unit × n − the line's renewal discount` and the subscription stores `Quantity`.

```bash
dotnet $BIN subscription-quantity --dry-run --list       # every multi-unit subscription line + its verdict
dotnet $BIN subscription-quantity --execute --limit 5    # canary
dotnet $BIN subscription-quantity --execute
dotnet $BIN subscription-quantity --dry-run              # after the queue drains: TO CORRECT = 0
```

Options: `--dry-run` / `--execute` (exactly one), `--tenant <guid>` (repeatable), `--limit <n>`, `--list`,
`--skip-preflight`. Reads Ordering (confirmed-family orders with their lines) and Payments (subscriptions), per tenant
inside the RLS scope. Each recurring line with quantity > 1 gets one verdict (`Subscriptions/SubscriptionQuantityPlanner.cs`):

| Verdict | Meaning | Sent |
|---|---|---|
| `ToCorrect` | Payments holds the subscription at quantity 1 **and** exactly the legacy price | yes |
| `AlreadyCorrect` | it already carries the line's quantity (also every subscription corrected by a previous run) | no |
| `NoSubscription` | Payments has none for (order, product, variant) | no |
| `Cancelled` | it never renews again | no |
| `UnexpectedPrice` | quantity 1 but not the legacy price — something else changed it; always listed for an operator | no |

The message is the live `SubscriptionRequested` built by `OrderStatusConsumer.SubscriptionRequestFor` (the mapping the
confirmation path publishes with), carrying the subscription's own snapshotted tax terms. It is **sent** to
`queue:subscription-requested` (Payments' `SubscriptionRequestedConsumer`, derived from the type) with a deterministic
message id per subscription and the `3c-backfill` header, after the usual broker preflight (only consumer
`3commerce.Payments.Api`, queue drained). Payments applies it through `Subscription.CorrectLegacyQuantity`: only a
subscription still at quantity 1 is re-priced, never a downgrade and never one that already carries a quantity, so a
redelivery or a re-run is a no-op. A period already attempted keeps its pinned amount (`RecurringChargePin`); the
corrected price applies from the next period. The customer's next renewal charges the corrected (higher) amount and nothing is sent to them — **run it before live customers exist; with live customers, send a notice first** (owner decision 2026-10-27).


## `payment-customer-email` — give old payment vaults their member's email

`payment_customer_email_backfill` (owner decision 2026-11-06, #332). A usage auto top-up charges the member's
**default saved card**, which Payments finds by tenant + the vault's email (`DefaultSavedCard.FindAsync`). A Payments
vault (`payments."PaymentCustomers"`) opened before #332 recorded no email until the member next opened their saved
cards, so its card was invisible: the top-up was skipped, and the "add a card" email (`UsageAutoLoadSkipped`) could not
reach them either.

```bash
dotnet $BIN payment-customer-email --dry-run --list      # every vault + its verdict (ids only, never an email)
dotnet $BIN payment-customer-email --execute --limit 5   # canary
dotnet $BIN payment-customer-email --execute
dotnet $BIN payment-customer-email --dry-run             # after the queue drains: MISSING = 0
```

Options: `--dry-run` / `--execute` (exactly one), `--tenant <guid>` (repeatable), `--limit <n>` (members),
`--list`, `--skip-preflight`. Reads Payments (vaults: tenants in platform scope, then each tenant's vaults in its RLS
scope) and Identity (`identity."Users"`, FORCE RLS — the vault's user id in the vault's tenant). Connection
`ConnectionStrings:Identity` is new in `backfill.settings.json` (`BACKFILL_ConnectionStrings__Identity`). Each vault
gets one verdict (`PaymentCustomers/PaymentCustomerEmailPlanner.cs`):

| Verdict | Meaning | Sent |
|---|---|---|
| `Missing` | the vault has no email and Identity has the account in the vault's tenant | yes — one command per member |
| `Recorded` | the vault already holds the account's email (also every vault filled by a previous run) | no |
| `Differs` | the vault holds a different email (the member changed it since); their next saved-cards visit records the current one | no — listed |
| `NoAccount` | Identity has no account with that user id in the vault's tenant | no — listed |

The command is `RecordPaymentCustomerEmail(TenantId, UserId, Email)` (`BuildingBlocks.Contracts.Payments`), **sent** to
`queue:payment-customer-email` — Payments' own `PaymentCustomerEmailConsumer`, the name derived from the type — with a
deterministic message id per (tenant, member) and the `3c-backfill` header, after the usual broker preflight (only
consumer `3commerce.Payments.Api`, queue drained). Payments applies it in the command's tenant scope
(`PaymentsTenantScope`, ADR-0024) through `PaymentCustomerEmailBackfill`: it records the email **only on that member's
vaults with none** — a known email is never overwritten — and, when the member already has a default card, publishes
`CustomerPaymentMethodReady` in the same outbox commit, so Usage resumes the top-ups it paused for want of a card. A
redelivery or a re-run is a no-op. Neither the tool's report nor Payments' log ever prints an email address.

## `support-order-owner` — give Support's old order copies their owner

`support_order_ownership` (ADR-0018 amendment 2026-11-27). Support's order-scoped customer endpoints — refundable
lines, `POST /rma`, the order's tickets and RMAs, ticket attachments — now serve **only the user who placed the order**,
recorded on Support's order copy (`support."OrderSnapshots"."UserId"`, from the appended `OrderConfirmed.UserId`).
A snapshot projected before that field existed has no owner, so those endpoints answer 404 to everyone — fail closed —
until this command fills it.

Since audit D3 (ADR-0093) the same send also fills the snapshot's **tenant** (`TenantId`, from `OrderConfirmed.TenantId`).
A tenantless snapshot is sent even for a guest order. Until it is filled, the admin RMA queue treats the order as the host
default tenant's, and its RMA refunds carry no `RefundRequested.TenantId` (Payments then matches by order alone).

```bash
dotnet $BIN support-order-owner --dry-run --list      # every ownerless snapshot + its verdict (ids only, never an email)
dotnet $BIN support-order-owner --execute --limit 5   # canary
dotnet $BIN support-order-owner --execute
dotnet $BIN support-order-owner --dry-run             # after the queue drains: MISSING owner = 0
```

Options: `--dry-run` / `--execute` (exactly one), `--tenant <guid>` (repeatable), `--limit <n>` (orders), `--list`,
`--skip-preflight`. Reads Support (`support."OrderSnapshots"` with `UserId IS NULL` or `TenantId IS NULL` — no RLS) and
Ordering (the orders by id in platform scope, then each tenant's orders with lines in its RLS scope). Connection
`ConnectionStrings:Support` is new in `backfill.settings.json` (`BACKFILL_ConnectionStrings__Support`).

| Verdict | Meaning | Sent |
|---|---|---|
| `Missing` | Ordering's order has a `UserId` | yes — the order's `OrderConfirmed`, rebuilt by `OrderConfirmedFactory` |
| `Guest` | a guest checkout (no user) — stays ownerless, so not self-service refundable (an operator refunds it) | no |
| `NoOrder` | Ordering has no such order (or it is outside `--tenant`) | no |

The event is **sent** to `queue:order-snapshot` — Support's own `OrderSnapshotConsumer`, the name derived from the
type, so no other service sees the copy — with a deterministic message id per order and the `3c-backfill` header,
after the usual broker preflight (only consumer `3commerce.Support.Api`, queue drained). The consumer, finding the
snapshot already there, **only fills a missing owner**: it never overwrites one, never touches the money or lines, and
a repeat is a no-op — so a re-run is safe and selects only what is still ownerless.
