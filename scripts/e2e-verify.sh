#!/usr/bin/env bash
#
# e2e-verify.sh — regression verification for 3commerce.
#
# Runs every end-to-end check exercised while building the project, so after you
# add new features you can confirm nothing previously working has broken.
#
# Usage:
#   scripts/e2e-verify.sh            # automated suites only (fast, deterministic, Docker for Testcontainers)
#   scripts/e2e-verify.sh --live     # ALSO boot the full stack and run live user-journey smoke flows
#   scripts/e2e-verify.sh --live-only
#
# Exit code is non-zero if any check fails.
#
# Live mode leaves the machine EXACTLY as it found it. Infra (scripts/lib/infra.sh, all-or-nothing): fully up ->
# used and left up; down -> the FULL set is brought up and taken fully down again at the end (also on Ctrl-C);
# PARTIAL -> refused (heal with scripts/dev-up.sh or clear with scripts/dev-down.sh, then re-run). On CI (CI=true)
# the default set is the core one (Postgres + RabbitMQ + Valkey); INFRA_SET=core|full overrides it, and CI's
# browser-e2e sets `full` on pushes to test/main (ADR-0058) so the portal + observability specs run there. The app stack (gateway + frontends) follows the same rule: reused, or booted + stopped.
#
# ─────────────────────────────────────────────────────────────────────────────
# COVERAGE CHECKLIST  (keep in sync — see the "test list" rule in AGENTS.md)
#
# Automated (encoded in test suites / build):
#   A1  Solution builds with 0 warnings (warnings-as-errors)
#   A2  Formatting clean (dotnet format --verify-no-changes)
#   A3  Backend unit + contract tests (Identity hasher/tokens, customer shopping
#       profile names + typed address defaults, tenant/RBAC/Authz
#       policy engine + PDP resolver, contract equality, DevSecretGuard refuses the
#       committed dev key outside Development — BL-11; Entity domain skeleton invariants;
#       Catalog tenant-scoped ProductModel identifiers/bundles/taxonomy invariants;
#       Catalog Storefront lifecycle plus public URL/currency/tax config invariants;
#       Catalog storefront duplication records its IMMEDIATE source (DuplicatedFromStorefrontId), Create
#       never sets it and no later change clears it (StorefrontDuplicateTests);
#       Catalog Publication readiness/SEO/fulfillment-source invariants;
#       Catalog go-live readiness storage: one table per signal + a read-only combined view
#       (StorefrontReadinessModelTests — the race-free shape of the readiness consumers);
#       Catalog Promotion aggregate invariants (ADR-0051): >=1 threshold (money and/or
#       quantity), >=1 reward, percent XOR fixed amount, scope<->product binding,
#       ordered inclusive active window, storefront match, activate/deactivate;
#       Catalog COUPON invariants (ADR-0052): code normalized to trimmed UPPERCASE, unusable
#       characters/over-length rejected, a code-gated promotion may carry NO threshold while an
#       automatic one may not, clearing the code of a thresholdless coupon refused, usage limits
#       null = unlimited and >= 1 when set;
#       Ordering Pricing engine: supplier/selling price inputs, tax-mode seam,
#       fixed/percent/product/category/storefront/bundle/free-shipping promotions,
#       best-discount-wins, quantity-tier promotions, DiscountMinor snapshots,
#       THRESHOLD promotions (money and/or quantity, storefront or product scope,
#       measured on the offer-resolved effective selling price excl. tax/ship/fees) and
#       combinability resolved by the SHARED PromotionEvaluator that checkout also calls —
#       best-exclusive vs sum-of-combinables by customer benefit, tie to the combinable set,
#       ascending-id tiebreak, no-FX currency guard, window bounds, fixed amount clamped to
#       its scope base, and a largest-remainder per-line allocation that sums exactly;
#       Ordering PREVIEW basis (ADR-0054, PromotionPreviewTests): the flat-499 divergence reproduced
#       (free shipping vs a cash discount picking different winners at 499 and at a real rate), a
#       KNOWN rate making the preview identical to the charge, an all-digital cart scoring free
#       shipping at 0, Settled when no shipping amount can change the winner, Provisional reporting
#       the GUARANTEED FLOOR with free shipping left undecided (and still allocating exactly), the
#       coupon variant, and a 400-trial sweep proving the preview never contradicts the charge;
#       Ordering COUPON gate + refusal reasons (ADR-0052): a code-gated promotion applies only on a
#       trimmed case-insensitive code match while an automatic one is untouched by any entered code,
#       stacking is still just the Combinable flag, a coupon out-competed by a better promotion loses,
#       and one fact per CouponStatus (unknown/inactive/not started/expired/wrong storefront-or-currency/
#       usage limit before threshold/per-customer limit/applied) plus the customer-key rule that makes a
#       guest checkout count (CouponTests);
#       Ordering per-line REFUND BASIS allocation (ADR-0055, OrderLineDiscountsTests): an order's whole
#       discount split across its lines — a uniform storefront percentage spread by line value, a
#       product-scoped promotion staying on the line it covers, the two stacked, rounding remainders
#       distributed so the parts sum exactly, and the subtotal clamp never allocating more than the
#       order actually discounted;
#       Ordering CHECKOUT GATES (ADR-0059, CheckoutGateTests + OfferResolutionTests): a cart in another
#       currency than its storefront's is refused (message names both currencies), STOREFRONT ADMISSION (ADR-0072):
#       a real gateway store header wins over a disagreeing client id, the client id counts only behind the synthetic
#       default, and an unknown / other-tenant / no-currency store is UnknownStorefront (21), a not-live one
#       StorefrontNotOpen (11) — no "no copy" pass; and supply availability is Catalog's ADR-0048 rule per storefront AND currency — offerless
#       = available, an approved offer only for another store/currency neither unlocks nor blocks, window
#       ignored for coverage; and ONE offer decides price, supply (supplier/fulfilment/billing) and COGS
#       (ResolveLineOffer, owner 2026-10-15): drawn from that same set — another store's or another currency's
#       offer never supplies the line, an all-store offer in the order's currency does; variant → store-scoped
#       → Priority → OfferId; the owner's example (all-store P1 X 10/6 vs store-A P2 Y 12/8 → A 12/Y/8, B
#       10/X/6); a price-less or out-of-window offer never outranks the priced one; a randomised sweep proves
#       the line offer IS the pricing offer whenever one exists (prices unchanged) and is always gate-eligible;
#       offerless = Unassigned;
#       CheckoutTests: the supply offer's supplier + unit cost ride the attempt onto the order line unbooked;
#       Ordering REFUSAL CODES (OrderingProblemsTests): the numeric checkoutBlock 0–29 / cartRefusal 0–8 wire
#       values never renumber, the status per code (409 price drift / cart being checked out / closed checkout / out
#       of stock — naming each short line, 402 payment not authorized, 503 payment / shipping / stock unavailable, 409 cart
#       currency conflict, else 400/404), one stable title per code (ADR-0059's two gates keep #282's shared
#       title), and the problem result carries code + detail + extra extensions; orderRefusal 0–4 (admin
#       cancel / mark-delivered, all 409) likewise never renumbers, has one title per code, and the
#       ChangedConcurrently problem carries "This order was just updated — refresh and try again." +
#       currentVersion (omitted when unknown);
#       ITaxStrategy home-regime/default-zero/export zero-rating behavior;
#       Ordering CheckoutAttempt before Order, per-storefront
#       order-number sequence starting at 1000, and campaign/storefront checkout snapshot seam;
#       Payments PaymentAccount lifecycle/readiness, tenant default/storefront override,
#       saved card/customer vault snapshots and active-method rules,
#       active-only checkout snapshot, provider mode snapshot, supplier bank approval,
#       payout instruction routing, supplier payable policy, balanced payable accrual,
#       and Xero tenant/storefront/category/supplier/product mapping precedence;
#       admin payment-account lifecycle endpoints (Draft→submit→activate, Live readiness guard — PaymentAccountAdminTests);
#       admin supplier-payout setup endpoints (masked bank account approval + payout instruction — SupplierPayoutAdminTests);
#       admin Xero mapping CRUD endpoints (XeroMappingAdminTests);
#       gateway production YARP config conventions + internal health-route and /api/{service}/internal/* blocks,
#       every service /internal endpoint excluded from OpenAPI (GatewayConfigTests);
#       Kafka stream envelope/topic/fake-producer/consumer/outbox-relay/domain-fact/privacy/replay/resilience contract guards (ContractTests, ADR-0034);
#       Quartz persistent scheduler config guards (ContractTests, msg_11);
#       Ordering variant-aware cart/projection: ProductCopies carry variants,
#       cart lines key by product+variant, and checkout/order lines snapshot variants)
#   A3d Unit · one receive endpoint per service (ADR-0060, ConsumerEndpointNameTests): every consumer/saga
#       queue name the shared kebab formatter derives — across all services.sh services + Notifications —
#       belongs to ONE service (a shared name = competing consumers); BuildingBlocks defines no consumers;
#       no explicit endpoint names / AddMassTransit outside AddServiceBus
#   A3e Unit · order-confirmed backfill tool (ADR-0060, tools/order-confirmed-backfill/tests): email evidence from
#       the Notifications delivery log (exact order reference; legacy rows by recipient+time — a certain match,
#       Missing only when no logged email can be the order's, Ambiguous otherwise, orphan/late emails and
#       pre-log orders never Missing), selection per target (eligible Confirmed ∧ ¬Disputed; shippable line with
#       no Shipment/HeldOrder; Missing email), tenant filter matched over ALL tenants, --limit, safe CLI
#       (--dry-run|--execute required), derived queue names + deterministic message ids, the rebuilt event
#       equals the live one, the worker now records order-confirmed:{id}, and a re-run after delivery selects 0;
#       storefront-duplicated command (StorefrontBackfill*Tests): each split copy selected for exactly the side it
#       lost (payment accounts / carriers) from its source, linked by copied publications (PublishedAt verbatim) or
#       an "X (copy)" name, the copied half and agreement of all candidates; complete copies, sources with nothing
#       to copy, owner-configured sides, lookalikes outside the lineage, archived/vanished targets never selected;
#       disagreeing candidates / no lineage / no candidate → undetermined; chains of split copies resolve in one
#       run and a canary (partial) delivery never stalls the rest; --limit oldest first; copy keys = the
#       services' own CloneForStorefront; a re-run after delivery selects 0; safe CLI, derived queue names,
#       deterministic message ids; Catalog's recorded link (DuplicatedFromStorefrontId) is exact when present —
#       evidence "link", one candidate, found without publications/name/audit, settles disagreeing candidates,
#       not second-guessed by a hand-configured half, a dangling link is undetermined (never inferred) — and
#       linked + older unlinked copies resolve in one run with a re-run selecting 0
#       subscription-quantity command (SubscriptionQuantityBackfillTests, ADR-0057 amendment 2026-10-27): only a
#       multi-unit recurring line whose subscription is still qty 1 at the legacy price (unit − line renewal discount)
#       is selected (3 × 2000 − 1500: 500 → 4500); carried / missing / cancelled / unexpected-price never sent; the
#       re-sent request is the live SubscriptionRequestFor mapping with the subscription's own tax terms; --limit caps
#       sends not counts; Payments applies it once (a redelivery is a no-op) and a re-run selects 0; safe CLI, queue
#       subscription-requested, deterministic message id; SubscriptionTests: CorrectLegacyQuantity never downgrades
#       or re-prices a carried quantity; payment-customer-email command (PaymentCustomerEmailBackfillTests — see A3zp)
#   A3fv Unit · Valkey brownout (ValkeyBrownoutTests, audit F13): RedisTimeoutException (a TimeoutException, not a
#       RedisException) is an outage everywhere — session cache misses to Postgres, the rate limiter reports
#       Unavailable (outage policy), dedupe reports not-processed (DB inbox); commands carry a 400 ms budget
#   A3f Unit · services wait for their bus (BusStartupTests): both AddServiceBus overloads set
#       MassTransitHostOptions.WaitUntilStarted with a bounded StartTimeout (Messaging:StartTimeoutSeconds, default
#       120; non-positive refused); a host whose broker is unreachable fails its start at the bound with
#       "Broker unreachable" instead of hanging or serving without a bus
#   A3g Unit · order-write race guards (OrderRaceGuardTests, ADR-0007 amendment 2026-10-11): the order-number
#       allocator connects through its OWN Npgsql pool (distinct Application Name, never enlisted), Order.Version
#       is the xmin concurrency token (xid column, no DDL), and GuestOrderOwnerVerified is consumed by
#       OrderStatusConsumer (the order partition), not by the EmailVerified sweep
#   A3h Unit · renewal + usage tax (ADR-0063 P4, RecurringChargeTaxTests): an inclusive charge extracts
#       amount × bps/(10000+bps) half away from zero — swept equal to checkout's formula for every amount 0..20000
#       at nine rates — and an EXCLUSIVE charge ADDS price × bps/10000 (swept equal to checkout's add-on at six
#       rates; owner decision 2026-10-15) so the charge is price + tax and the net is the price; 0% /
#       destination-exempt add/post nothing, an unprojected rate is Unknown (never guessed) and charges the bare
#       price, a 0-decimal currency rounds to whole yen, the renewal-shaped Sale books net + tax to the store's own
#       accounts (AUD/EUR/JPY/USD/CAD, every line Currency, one side each), and a full refund nets it to 0
#   A3i Unit · projection waits + outbox delivery (EventuallyTests, OutboxDeliveryTests): the shared Eventually
#       helper polls on Stopwatch (awake) time, not the wall clock a sleeping Mac jumps, and looks once more after
#       its budget; a condition that never holds throws the caller's error. AddServiceBus runs the bus-outbox
#       DELIVERY transaction READ COMMITTED (one delivery service, replacing MassTransit's) while consumer
#       transactions stay REPEATABLE READ — MassTransit's parallel REPEATABLE READ deliveries collided with 40001
#   A3j Unit · no secrets in email logs (NotificationEmailSafetyTests, audit P0-2): Development logs the full
#       email (the live lane greps verify/reset links from .run/notifications.log); Production/Staging/other log
#       subject + reference + a recipient hash, never a link, token or address; EmailSenderGuard refuses a
#       non-Development host without Notifications:Email:AllowLoggingSender=true, the real Program refuses to boot
#   A3k Unit · release stamping (ReleaseIdentityTests, ADR-0064): InformationalVersion <ver>+<sha>[-dirty] →
#       service.version <ver>+<sha7>[-dirty] + vcs.ref.head.revision <sha>; host environment → deployment.environment.name
#       (dev/test/prod/ci); explicit OTEL_RESOURCE_ATTRIBUTES wins per key (percent-decoded); a build without a SHA
#       starts with no revision; a real host's tracer + meter resources share one release identity + instance id
#   A3l Unit · exclusive-tax renewal + usage CHARGES (RecurringChargeAmountTests, owner decision 2026-10-15): with a
#       RECORDING provider the rail is asked for exactly price + checkout's add-on on a renewal (exclusive 1083,
#       inclusive 2200, exempt/0% 1000, JPY ¥1081, pre-snapshot subscription follows the store, two USD stores
#       1083/1000/1089) and on a usage charge (once, even redelivered; a failed charge posts nothing); the period
#       history row records the charge; an unknown rate on an exclusive store logs an ERROR and still renews; the
#       amount is PINNED per idempotency key: a renewal retried after a provider outage AND a rate change re-sends
#       the same key with the same 1083 (not re-priced), a redelivered usage charge likewise and posts once, and
#       the next period is a new key at the new rate (1100); a nightly run commits EACH renewal before the next
#       provider call (another connection sees it), a provider failure on renewal 2 duns only it while 1 and 3 stay
#       committed, and renewal 2 then retries under the same key for the same amount
#   A3m Unit · per-line tax breakdown (ADR-0063 P1, TaxBreakdownTests): StorefrontRateTaxStrategy's inclusive/exclusive
#       rounding equals checkout's old inline double arithmetic over every rate step 0..10000 (and amounts 0..20000 at
#       eight rates); 20,000 seeded random carts (exempt lines, promotion + storefront discounts incl. over-allocation,
#       shipping on/off, 0%, both regimes) tax EXACTLY what the old inline checkout did and Σ line tax + shipping tax
#       == the total; largest remainder (ties to the earliest line; per-line rounding would drift 99 vs 100); ship-rule
#       exemption → Exempt + reason, a fully exempt cart's shipping follows the goods; net bases (inclusive base + tax
#       = paid); ISO exponents 0/2/3 (JPY/AUD/BHD) half away from zero; the pricing engine's breakdown sums to its tax;
#       the attempt hands its facts to the order verbatim
#   A3n Unit · unsettled renewals dun + renewal price × quantity (owner decisions 2026-10-27, ADR-0057 amendment;
#       SubscriptionRenewalOutcomeTests, SubscriptionRenewalQuantityTests, SubscriptionRenewalActionEmailTests): a
#       Failed / RequiresAction / Cancelled renewal outcome duns to PastDue (committed), the period does NOT advance,
#       no history row, no ledger entry; RequiresAction publishes SubscriptionRenewalActionRequired with the pinned
#       amount (1083) + period end and a decline SubscriptionPaymentFailed (next retry day 1, cancels day 7); the retry
#       is the same period with a fresh key (-a1) and the same amount (after a rate change) and renews exactly once;
#       the nightly run duns an unsettled renewal and retries it on day 1; an unsettled usage charge posts nothing,
#       logs it, and a re-send charges the same pinned amount once; a
#       subscription line renews at unit × qty − the line's renewal discount (2×2000 → 4000, 3×2000 − 1500 → 4500,
#       never negative) and SubscriptionRequested carries that total + Quantity; a 2-unit subscription renews at its
#       line total with tax on that total (US 4000 → 4330, AU GST 4400 → 400 tax); a pre-quantity request covers 1
#       unit; the RequiresAction email goes to the subscriber with the amount, "has not been charged", the account
#       link and a per-period delivery reference
#   A3o Unit · stored-precision subscription times (SubscriptionStoredTimeTests): Postgres keeps microseconds, a Linux
#       clock 100 ns ticks — a subscription started at …54.1755249 holds …54.1755240 (period start/end, created/updated,
#       first history row), so its renewal key renew-{id}-{periodEnd:O} is the same before and after a reload; renew,
#       dun, cancel and a quantity-backfill correction stamp stored-precision times, and so do the dunning clocks
#       (DunningStartedAt, LastAttemptAt, an issued attempt key, a changed instrument) so a retry's due time is the
#       same in memory and reloaded
#   A3p Unit · dunning retries + the complete-payment page (owner decisions 2026-10-27, SubscriptionDunningTests):
#       retries fall on days 1, 3 and 7 after the first failure (a customer attempt in a window counts; missed days
#       collapse into one), each with a FRESH key (-a1..-a3) and the SAME pinned amount (1083, through a rate change);
#       the day-7 failure cancels the subscription (period never advanced, nothing posted) and publishes
#       SubscriptionCancelledForNonPayment, the earlier ones SubscriptionPaymentFailed with the next retry; a retry
#       that settles renews once and clears dunning; a provider outage reuses the unanswered key, sends no email and
#       does not use up a retry; the customer pays on-session (CustomerPresent) with another saved card that becomes
#       the renewal card, sees no email; not theirs → null, not past due → NotPastDue, unknown card →
#       UnknownPaymentMethod; a 3-D Secure attempt settles once from the provider's success event (redelivered) and
#       money for a closed period is never booked; the dunning emails link /account/subscriptions/{id}/pay with the
#       next retry / cancellation dates and per-period references, and their consumers send them
#   A3q Unit · seller tax identity (ADR-0063 P2): per-scheme tax-ID formats — EuVat (all 27 Member-State prefixes +
#       XI, EL→GR), GbVrn, NzGst, CaBn, ChUid, UsStateSalesTaxId (state required) + ABN/ACN unchanged — each invalid
#       shape names its field (Value/Jurisdiction) (TaxIdentifierFormatTests); seller designation + establishments:
#       key slug unique/immutable, jurisdiction defaults to and stays within the address country, only the seller has
#       them (SellerEstablishmentTests); LegalEntityChanged full snapshot for the seller only + TaxIdScheme contract
#       mirrors EntityIdentifierType (LegalEntityChangedTests); storefront TaxJurisdiction/SellerEstablishmentKey
#       validation, null keeps / "" clears, cloned on duplication (StorefrontTaxIdentityTests); a pre-P2
#       StorefrontConfigChanged JSON still deserializes (MassTransit options) and projects with "" defaults
#       (StorefrontConfigBackCompatTests)
#   A3r Unit · EU OSS tax strategy (ADR-0063 P1b, EuOssTaxStrategyTests): the EU-27 standard-rate fixture (typed
#       independently; nothing in force before OSS start 2021-07-01); a German store over the threshold charges every
#       other Member State's rate under OSS; at/under EUR 10,000 (current AND preceding year, net of VAT) the home rate
#       == StorefrontRateTaxStrategy, strictly over it — including the crossing sale — the destination rate; a non-EUR
#       store's cross-border EU sales take the destination rate; an explicit destination overrides the ship-to; rate
#       changes at LOCAL midnight (SK 2025-01-01, EE 2025-07-01 vs a UTC-date rule, FI, RO, LU) and a future row only
#       from its date; inclusive stores charge the shelf price unchanged (HU 27 % extracted from 12399) while exclusive
#       ones add it; exempt lines stay exempt; per-category rates + shipping at the highest goods rate, 5,000 random
#       mixed-rate carts well-formed; selection by TaxJurisdiction (DE-BY, EL→GR; AU/US-CA/GB/CH/NO/"" keep the single
#       rate); 10,000 random carts on non-EU / unconfigured stores (and EU domestic) byte-identical to
#       StorefrontRateTaxStrategy; EuDistanceSale rows only for confirmed cross-border EU orders (net of VAT)
#   A3s Unit · buyer identity at checkout (ADR-0063 P3): the bill-to defaults to the ship-to address and a supplied
#       one is normalized; the business block needs a company (<= 200), a tax ID needs its scheme and a scheme its
#       tax ID, every scheme's well-formed ID is normalized with its jurisdiction (EL→GR, ABN→AU, a US state ID
#       takes a US bill-to's state) and each malformed one is refused naming buyer.companyName / buyer.taxId /
#       buyer.taxIdScheme / buyer.taxIdJurisdiction; the order copies bill-to + block verbatim with its money
#       untouched; CheckoutBlock 17 InvalidBuyerIdentity is a 400 (BuyerIdentityTests, OrderingProblemsTests);
#       Ordering's AND Identity's (P3b) copies of the per-scheme format rules agree with Entity's on every scheme ×
#       value × jurisdiction of a corpus that both accepts and rejects, and the profile's bounds + field names equal
#       checkout's (BuyerTaxIdFormatParityTests)
#   A3t Unit · renewal + usage charges are payments (renewal_usage_refund_path, RecurringChargePaymentTests): a
#       settled renewal / usage / 3-D Secure-settled renewal records its own Payment (kind, renew-{id}-{seq} /
#       overage-… reference, its intent, 1083 with tax 83 == Ledger.TaxOf(its entry)); an unsettled one records none;
#       a refund by chargeReference (single refund consumer, test harness) refunds that intent and nets every account
#       to 0, partial refunds 500 + 583 reverse 38 + 45 = 83 then refuse more; a refund by order reaches only the
#       order's checkout payment; a foreign / unknown reference is refused; a renewal dispute books
#       {ref}:chargeback with its own tax and a win reinstates it; a late success webhook for a refunded renewal posts
#       and publishes nothing; the LocalMock rail gives each usage charge its own intent
#   A3u Unit · settled-charge events + usage charge failure feedback (ADR-0063 P4b; owner decision 2026-10-27,
#       usage_charge_failure_feedback): a settled renewal / usage charge publishes exactly one SubscriptionRenewalSettled /
#       UsageChargeSettled whose P1-shaped facts equal its ledger entry (inclusive / exclusive / exempt / 0% / unknown
#       rate; the pinned rate even after a rate change), also when settled later by the provider's success event
#       (redelivered), never for Failed / RequiresAction / Cancelled (SettledChargeEventTests); a declined usage charge
#       publishes UsageChargeFailed and is retried on days 1/3/7 with fresh keys (-a1..-a3) and the same pinned amount,
#       then abandoned (Final); an unanswered provider duns silently and reuses its key; late money settles it once
#       (UsageChargeDunningTests); Usage takes back an auto-load credit once, holds further top-ups / suspends billable
#       usage, re-grants on settlement, never bills an overage twice, and an overage reference is unique per period
#       (UsageChargeFeedbackTests); contracts round-trip with numeric enums, a pre-P4b usage charge request still
#       deserializes, the tax-fact vocabulary equals Ordering's, the declined / suspended emails name the next retry /
#       suspension and their consumer sends them (SettledChargeContractTests); ConsumerEndpointNameTests (A3d) sees
#       UsageChargeFailed on two queues (usage-balance-charge-failed, usage-charge-failed-email)
#   A3v Unit · invoicing contract facts (ADR-0063 P5): OrderConfirmed publishes the order's storefront, number,
#       totals, scheme / jurisdiction / destination, bill-to, buyer, shipping tax, capture time and each line's id +
#       P1 tax facts verbatim (Σ line tax + shipping tax == TaxMinor; a pre-P1/P3 order publishes NotRecorded / null,
#       never a guessed bill-to; Ordering's tax enums cross by the same numbers) (OrderConfirmedInvoicingFactsTests);
#       a pre-P5 OrderConfirmed / RefundRequested / RefundCompleted deserializes with every new field defaulted and
#       still applies (Support snapshot, amount-only RMA refund, Notifications email), and the facts round-trip with
#       enums as numbers (InvoicingContractFactsTests); an RMA refund's lines are their discounted values summing to
#       the amount (largest remainder under the gross cap, 2,000 random requests), no shipping, kind Return, and an
#       unattributable one goes out amount-only (RmaRefundAttributionTests)
#   A3w Unit · stored-precision order times (OrderStoredTimeTests): an order confirmed at …02.5351758 holds
#       …02.535175 (what Postgres stores), so OrderConfirmed.CapturedAt published from the in-memory order equals the
#       one the backfill rebuilds from the row (the A4–A6 OrderConfirmedBackfillTests failed on Linux CI without it)
#   A3x Unit · audit hash at stored precision (audit_chain_timestamp_precision, ADR-0029 amendment 2026-11-04;
#       AuditStoredPrecisionTests): a clock pinned at …54.1755249 records entries at …54.1755240 that verify EXACTLY after
#       a Postgres-style reload (0 legacy); a chain written the pre-fix way (hashed over 100 ns ticks 9/0/1/5/3) verifies
#       fully after the reload with 4 legacy entries, and new entries chain onto it; moving a legacy row's stored time by
#       ±1 µs / −1 ms / +1 s, editing it or dropping one still breaks the chain; a sub-µs time not from Postgres is never
#       searched; the publish-only AuditEmitter publishes the stored-precision time its hash covers
#   A3y Unit · refunds need payment.refund (refund_permission_enforcement, owner decisions 2026-11-04 / 2026-11-05,
#       ADR-0025 amendment): the service PEP (PermissionGateTests) asks the PDP by the caller's sub + tenant (empty principal id),
#       passes an allowed decision, answers a denied one / a 404 (no principal behind an admin-role user) / a decision
#       for another permission / a caller without a sub with 403 problem+json (errorCode permission_denied, permission)
#       and a Denied audit entry, and fails CLOSED with 503 (authorization_unavailable, no audit) on a 500 / 503 /
#       unreachable PDP; the built-in roles granting payment.refund are exactly admin + finance + support, and
#       finance/admin/support are allowed while ops/merchandiser are not; Support's default survives repeated re-seeds
#       (what every login runs) and a pre-2026-11-05 Support role gains it; a user-keyed decide request without a
#       tenant resolves nothing (PolicyDecisionServiceTests)
#   A3z Unit · saved default business identity (ADR-0063 P3b, BusinessIdentityTests): a company without a tax ID is
#       kept trimmed; each scheme's ID is normalized with its jurisdiction (EL→GR, ABN→AU, CA BN narrowed to CA-QC,
#       a US state ID with its US-XX); a missing company / tax ID without scheme / scheme without tax ID / malformed
#       ID / mismatched or missing jurisdiction / unknown scheme is refused naming CompanyName / TaxId / TaxIdScheme /
#       TaxIdJurisdiction; values past the column bounds are refused, never truncated; save + clear on the User
#   A3zd Unit · per-line tax destination (ADR-0063 § 16, tax_p1b_followups_per_line_destination,
#       PerLineTaxDestinationTests): download/subscription/usage lines go to the bill-to country, every other line
#       (and the shipping) to the ship-to; over the threshold a mixed cart taxes each destination at its own rate (AT
#       goods 20 % + HU e-book 27 %), shipping rides the goods even when a service abroad has the higher rate, two
#       destinations at one rate round separately, exempt goods take the shipping with them; the threshold counts
#       only the cross-border components (home goods do not push a sale over); 10,000 random single-destination carts
#       byte-identical to an oracle copy of the pre-split strategy, non-EU stores ignore the bill-to; 5,000 split carts
#       well-formed; EuDistanceSale writes one row per destination crossed into (a pre-change line falls back to the
#       order's destination); the line destination reaches Order and OrderConfirmed ("" from a pre-change event)
#   A3zt Unit · EU special VAT territories + Northern Ireland (ADR-0063 § 16, tax_p1b_followups_special_territories,
#       EuVatSpecialTerritoriesTests): every Art. 6 territory found by each identifier (ISO code IC/EA/AX/GP/MQ/GF/RE/
#       YT/MF, ISO 3166-2 ES-CN/GC/TF/CE/ML, FI-01, GR-69, FR-971..976/FR-MF, verified postcodes 35/38/51/52/22/971..976,
#       AX-/FI- prefixes dropped) and applied; mainland addresses (Madrid, Marburg 35037, Helsinki, Paris, Monaco 98000
#       in FR, Athens, Rome, Berlin, Madeira) are not; unverified postcodes (Heligoland 27498, Büsingen 78266, Livigno
#       23041, Campione 22061, Athos 63086) are recognised but taxed as the Member State; XI (code, GB-NIR, BT postcode)
#       is XI for goods and GB for services, negative controls SW1A/B1/BTX/IE; Monaco is France; exports are
#       zero-rated (OutsideEuVatArea over a ship rule, shipping too, scheme Export) at any turnover, ES store to its
#       own Canaries/Ceuta/Melilla too; an e-book billed to Tenerife is exported while Madrid goods are taxed; Canaries
#       goods + French e-book split export/OSS; XI goods at 20 % OSS / home under the threshold; exports never need or
#       count toward the threshold; non-EU stores unchanged
#   A3ze Unit · saved card billing address (mem_2, CardBillingAddressTests): trimmed, country upper-cased, blank region
#       dropped; a missing name / street / city / postcode or a country that is not 2 letters is refused naming the
#       part; oversize parts are refused, never truncated; a card sets + clears it with UpdatedAt at stored (µs)
#       precision; a removed card cannot take one; the charge snapshot never carries it (money path unchanged)
#   A3zu Unit · auto top-ups charge the default saved card (jobmgr_3_settlement, owner decision 2026-11-06,
#       UsageAutoLoadSavedCardTests in Payments + Usage, UsageAutoLoadSkippedContractTests): an auto-load is charged
#       off-session on the customer's DEFAULT card (never a non-default one); with no default card (no vault, only a
#       non-default card, the default removed, another customer's card, a vault whose email is unknown) it is SKIPPED —
#       no provider call, no pin, no attempt, no posting, never dunned — and UsageAutoLoadSkipped is announced once; an
#       overage with no card is charged as before; a retry under a fresh key charges the card that is default now, an
#       unanswered one keeps its key and card. Usage takes the skipped credit back once, pauses auto-load (no top-up
#       from usage or the sweep, billable usage beyond the credit refused without overage, no hold) and resumes on a
#       later CustomerPaymentMethodReady (topping up at once) — never on a stale report, never paused by a crossed skip;
#       the add-a-card email and both events round-trip with numeric enums; ConsumerEndpointNameTests sees the new queues
#   A3zv Unit · usage "complete payment" page (usage_charge_pay_page, UsageChargePayTests): the customer pays a past-due
#       usage charge ON-SESSION under a fresh key (-a1) with the pinned amount (1083), it settles and announces once and a
#       second visit pays nothing (NotPayable); the customer's own decline publishes no UsageChargeFailed (no email) and
#       counts as an attempt; a 3-D Secure answer settles once from the provider's success event (delivered twice); an
#       abandoned charge is still payable; a settled / skipped charge is NotPayable and another customer's or tenant's
#       charge is not found (no provider call); the customer may choose another of their own cards, never someone else's
#       (UnknownPaymentMethod). The usage decline / final emails link /account/usage-charges/{reference}/pay
#       (SettledChargeContractTests)
#   A3zw Unit · OSS renewals (ADR-0063 § 16, owner decision 2026-11-06; OssRenewalTaxTests, OssSubscriptionTermsTests,
#       EuStandardVatRateParityTests): an OSS subscription on a German 19 % store renews at its destination's rate (FR
#       20 % contained: 200 of 1200) and announces scheme Oss + rate 2000 + destination FR; the rate is the one in force
#       on the charge's LOCAL date (Tallinn: 22 % at 23:30 on 30 June 2025, 24 % at 00:30 on 1 July); a retry after the
#       rate changed charges the pinned 1220; a Domestic / pre-change subscription keeps the store's rate; an exempt OSS
#       line adds nothing; an unknown destination falls back to the store's rate with an error. The subscription request
#       carries the LINE's scheme + destination (the order's for a pre-#329 line; Domestic for a home-country line of an
#       OSS sale; never OSS outside the EU; XI goods are OSS). An exported (Canaries) subscription renews zero-rated,
#       Exempt / OutsideEuVatArea / scheme Export (negative control: the domestic one at 21 %). Payments' copy of the EU
#       standard rates (+ XI) equals Ordering's EuVatRateTable on every day and every local-midnight edge
#   A3zo Unit · .NET instrumentation (observability audit P0-3/P1-1/P1-4/P1-5/P1-6/P2-4; ServiceTelemetryInstrumentationTests,
#       StreamTracePropagationTests, BlazorTelemetryTests): HTTP server + client spans record exceptions; Npgsql DB spans
#       are kept inside a trace and parentless background-poll roots dropped; MassTransit + 3commerce.streams spans and
#       the MassTransit + System.Runtime meters export; Redis spans only with Telemetry:Redis:Tracing; the light Blazor
#       telemetry pulls no MassTransit/EF/Npgsql and registers the circuit handler. Kafka envelope (ADR-0034 amendment):
#       a pre-amendment envelope parses with no context (ADR-0055 back-compat) and processes under a new root; staging
#       captures the request's traceparent/tracestate (+ W3C headers), none outside an operation, an existing one is
#       kept; relay → publish → consume are children of the request span (link too), the handler runs in that trace, a
#       failing handler marks the span Error with an exception event. Blazor: tenant/user described by opaque ids only
#       (email or a non-GUID claim → unknown, anonymous circuits → anonymous); sign-in reads them from Identity's
#       GET /session and never fails without them; /session answers any role; the error reference is the trace id
#       Security logs (ADR-0065 Q2, SecurityLogTests): AuthService, PermissionGate and the gateway's SessionAuthMiddleware
#       categories match the collector's transform/security_category regex (read from the real config); auth lines carry
#       user/tenant ids + counts, never an email; a PDP denial (not granted / no principal / no subject) logs permission +
#       principal + tenant, an allowed action nothing; a rejected session logs once per token per minute without the token
#   A3zx Unit · OSS threshold crossing (ADR-0063 § 16, oss_renewal_threshold_crossing; OssRenewalThresholdTests,
#       RenewalDistanceSaleTests, EuStandardVatRateParityTests): a Domestic subscription sold from a German 19 % store to
#       France renews at FR 20 % (1200, scheme Oss + FR) once the seller's copied running total is over EUR 10,000 — the
#       preceding year strictly over (1,000,001; at 1,000,000 it stays 1190 Domestic) or the current year plus this
#       renewal over (999,001 + 1,000; 999,000 + 1,000 stays home); only this seller's EUR rows of the preceding + current
#       year count; a non-EUR renewal takes the destination rate as checkout does; home-country, non-EU, unconfigured,
#       non-EU-seller, pre-scheme and exempt subscriptions are never re-decided; an OSS one is never downgraded; a declined
#       period retried after the crossing keeps its pinned 1190 Domestic and the NEXT period is OSS. A settled renewal of a
#       cross-border line adds its own running-total row (keyed by its reference; nothing for home, non-EU, exported,
#       non-EU-store or zero-net renewals). The threshold and the home-state rule equal Ordering's
#   A3zy Unit · per-destination OSS tax accounts (ADR-0063 § 16, oss_per_destination_tax_accounts; OssTaxAccountTests,
#       OssTaxSharesTests): the OSS part of a charge's tax is posted to tax.store-{id}.oss.{CC} per Member State and the
#       rest to the store's account (a 1300 sale with 300 tax, FR 200 + IT 50 → 50 / 200 / 50); a charge without an OSS
#       part posts byte-identically; refunds in three parts and a chargeback after a partial refund net every tax account to
#       0 (largest-remainder allocation, the final reversal closes each destination exactly); an OSS renewal books FR's 200
#       on the FR account and its refund reverses it there (negative control: a Domestic renewal stays on the store's);
#       checkout reports each destination's OSS tax (mixed AT/HU, home goods + FR e-book → FR only, XI goods, none under
#       the threshold / for an export / a non-EU store; Σ ≤ the tax over 3,000 random carts); the unattributed OSS
#       fallback is a shared code; a Domestic FR renewal re-decided under OSS after the threshold crossing (the PINNED
#       destination) books FR's 200 on tax.store-{id}.oss.FR (payment FR:200) and two half refunds reverse it there
#       (negative control: a seller under the threshold books DE's 192 on the store's account); the pinned retry of a
#       pre-crossing period stays on the store's account, the next period goes to oss.FR
#   A3zz Unit · manual-service place of supply (ADR-0063 § 16, owner decision 2026-11-15; ManualServicePlaceOfSupplyTests):
#       a ManualService line (installation, assembly) is supplied where performed — the ship-to: billed to France but
#       installed in Germany it is DE at 19 % Domestic (negative control: the same line as a digital download is FR 20 %
#       under OSS); installed in France over the threshold it is FR 20 % OSS, under it the home 19 %; in Northern Ireland it
#       follows the UK (GB) while goods are XI
#   A3zs Unit · checkout settles in the ORDER's tenant (settlement_account_tenant, ADR-0039 amendment 2026-11-26;
#       CheckoutSettlementTenantTests, the real AuthorizePaymentConsumer + keyed registry + mode resolver on the harness):
#       a second tenant's card checkout acquires through ITS storefront's default account (polar → Payment.Provider
#       polar, the rail asked with that account) and a PayPal checkout through its PayPal account; another tenant naming
#       the storefront gets the synthetic host default; a message with no (or an empty) TenantId falls back to the host
#       default tenant (configured, else the seeded one) and logs a warning naming the order
#   A3zp Unit · payment vaults learn their member's email (payment_customer_email_backfill, ADR-0060 amendment
#       2026-11-19; PaymentCustomerEmailRecordTests in Payments + PaymentCustomerEmailBackfillTests in the tool, A3e):
#       a vault with no email learns the (normalized) account email and, with a default card, announces
#       CustomerPaymentMethodReady and the card becomes findable by email; without a card nothing is announced; a known
#       email is never overwritten; another tenant's vault is untouched; invalid commands do nothing; through the real
#       PaymentCustomerEmailConsumer (test harness) a redelivery changes nothing and announces once. Tool: selects only
#       vaults with NO email whose account is in the vault's tenant (Recorded / Differs / NoAccount never sent), one
#       command per member, --limit caps sends not counts, a re-run selects 0, the report never prints an email, safe
#       CLI, queue payment-customer-email, deterministic message id per (tenant, member)
#   A3zn Unit · Support order ownership contract + backfill (support_order_ownership, ADR-0018 amendment 2026-11-27):
#       OrderConfirmed.UserId is appended — a pre-owner event deserializes to null and projects an ownerless snapshot,
#       a sent owner round-trips onto it (OrderConfirmedOwnerContractTests); OrderConfirmedFactory carries the order's
#       UserId, null for a guest (OrderConfirmedMappingTests); the support-order-owner command sends only ownerless
#       snapshots whose order has a user (Guest / NoOrder reported, never sent), --tenant / --limit narrow the sends
#       oldest first, queue order-snapshot, deterministic message id, safe CLI (SupportOrderOwnerBackfillTests)
#   A3zq Unit · GlitchTip error inbox (ADR-0067; ErrorTrackingTests): off without a DSN (nothing registered); DSN from
#       Sentry:Dsn then SENTRY_DSN; options = release service.version + environment + server/service tags, Error events
#       only, no breadcrumbs / PII / user / sentry-trace+baggage+traceparent headers / HTTP-client capture; an event gets
#       the OTel trace + span id (context + trace_id tag) and the route template, and loses emails, tokens, secrets,
#       JWTs, the raw RequestPath scope tag and any user/request data; 4xx IProblemException/BadHttpRequestException are
#       filtered, 5xx and defects kept; /health/error-probe exists outside Production only; end to end through a fake
#       ingest: the probe's 500 becomes ONE event with the release, the trace id of its problem+json and its route, a
#       409 none
#   A3zr Unit · continuous profiling (ADR-0068; ProfilingTests): span profiles only where the native Pyroscope profiler
#       is loaded (Linux + CORECLR_ENABLE_PROFILING=1 + PYROSCOPE_PROFILING_ENABLED; never on macOS bare-run); every
#       .NET Dockerfile carries the byte-identical, checksum-pinned profiler stage, copies it, names the CLR profiler,
#       never enables it itself, and sets PYROSCOPE_APPLICATION_NAME = the service.name its Program.cs registers
#   A3zs Unit · shipping from a recorded quote (ADR-0071, audit F6/F20; ShippingChargeTests + CarrierAdapterTests): the
#       flat fallback is per currency in its own minor units (499 AUD/USD/EUR, ¥500, KD 1.500 = 1500, ¥35.00 CNY), none
#       for an unlisted currency, a Shipping:FlatFallback override (major units) wins; a quote is refused when unknown,
#       for another storefront, another ship-to country/postcode, expired, negative, or in another currency (never
#       converted); the keyless Fake quotes in the requested currency with its exponent (21.50 → EUR 2150, ¥22, KD 21.500)
#       while a real carrier keeps its own; a recorded quote normalizes currency + destination and refuses a negative amount
#   A3zt Unit · durable checkout timeout (ADR-0073, audit A3; CheckoutStateMachineTests, MassTransit harness): CartSubmitted
#       stamps ExpiresAt = CreatedAt + 30 min on the saga row (no scheduled message); CheckoutExpired cancels with
#       OrderCancelled("checkout timed out") and finalizes; an expiry after payment, or for an unknown order, is discarded
#       (no OrderCancelled, no fault)
#   A3zu Unit · checkout idempotency (ADR-0074, audit A4; CheckoutIdempotencyTests + CheckoutStateMachineTests): an
#       Idempotency-Key is optional, trimmed, ≤ 200 printable ASCII (else refused); a used key re-authorizes an attempt
#       awaiting payment only within 12 h (inside the PSP's 24 h key memory), replays a placed order, refuses a cancelled
#       one; the saga starts with an EMPTY intent id and still confirms, CheckoutAuthorizationFailed cancels with
#       OrderCancelled("payment not authorized"), and is discarded for a finished checkout; Payments' re-attach
#       (CheckoutReattachAuthorizeTests) repeats the first PSP call exactly — same key, amount, card, SetupFutureUsage — and
#       keeps ONE Payment
#   A3zz2 Unit · early webhooks are retried, not lost (ADR-0075, audit A5 / messaging F3; EarlyWebhookTests +
#       StripeDisputeWebhookTests): an event for an intent no payment carries is NOT inbox-recorded — parked
#       (UnmatchedWebhookEvents, delivery count) and Deferred (the endpoint's 409); the redelivery after the intent is
#       written books ONE sale + ONE PaymentSucceeded, a duplicate changes nothing; an event carrying its order
#       (Stripe metadata.order_id) attaches to the order's payment still waiting for its intent, never one with another
#       intent; past the retry window (default 24 h, configurable) it is accepted unmatched + error-logged; parked events
#       unseen for the window are purged; a known renewal/usage attempt's event is recorded, never parked; the consumer
#       writes the Pending Payment BEFORE the provider call and a row left without its intent is completed by the retry
#   A3zz2s Unit · Stripe request shapes (audit E17, ADR-0107; StripeRequestShapeTests, fake Stripe HTTP): a guest card intent
#       sends amount/currency/automatic methods + order metadata and NO customer, payment_method or setup_future_usage (an
#       absent value is omitted, never sent empty); a saved-card charge sends customer + method + confirm + off_session and
#       no automatic methods; saving the card sends off_session future usage; a BECS/SEPA mandate setup is restricted to
#       the scheme's one bank-debit type
#   A3zz3 Unit · payments for cancelled orders are refunded (ADR-0076, audit A6 / money F7, D1; OrphanPaymentRefundTests +
#       ProviderCancelTests): OrderCancelled records the cancellation, cancels the open intent at its provider (cancel key
#       cancel-{orderId}) and voids the payment — also a Failed one, and one that never got an intent, without asking the
#       provider; a late success is booked AND refunded in full through ExecuteRefund (sale + refund balance, one provider
#       refund under the derived refund id), never PaymentSucceeded; a cancellation after the payment succeeded refunds it
#       under the same id; duplicate successes / cancellations / refund requests refund nothing more; a failure event for a
#       cancelled order tells no saga; a stale success for a refunded payment is not re-booked; an authorization for a
#       cancelled order is refused before the provider, and one cancelled during the provider call cancels the fresh
#       intent; Stripe cancels under our key and reads back an intent it will not cancel (succeeded → AlreadySucceeded,
#       processing → NotCancellable), lets other errors through; the mock adapters always cancel
#   A3zz4 Unit · RMA refunds include tax and attribute correctly (ADR-0077, audit A7 / money F11 + F12 + F3;
#       RmaRefundTaxTests + RefundReversalSplitTests): on a tax-EXCLUSIVE store a full return gives back each line WITH its
#       added tax (everything but the shipping), one of three units its share (81 of 242), and a line returned unit by
#       unit gives back exactly its whole value (81 + 81 + 80); an inclusive store's refund is unchanged; a snapshot
#       without tax facts refunds its pre-tax value; the refund lines state their tax (scaled under the gross cap);
#       Payments reverses an attributed refund's line tax and named shipping (the audit's 2499 + 499 EUR order: tax 417,
#       shipping 0), pro-rates only amount-only refunds, the refund that completes the payment takes the tax and
#       shipping still standing (333 + 333 + 334 → 0 left) and a chargeback after an RMA takes exactly the rest — every
#       store account nets to zero; an attribution that does not add up is treated as amount-only
#   A3zz5 Unit · stock held at checkout (ADR-0078, audit A8 / money F15 + messaging F15; InventoryReservationTests):
#       confirming never consumes more than is reserved or on hand (no floor at 0 — a short order is held instead);
#       a StockReservation ends once (expire / release), a paid order re-opens and pins it with no expiry, a confirmed
#       one is final; a release before its reservation leaves a Released tombstone
#   A3zz6 Unit · product sellability (ADR-0079, audit A9 / money F8 + F9 + F10, security F-B, messaging F2;
#       ProductSellabilityTests): a product sells on a store only when Active AND published there — Inactive, Deleted,
#       an unknown status, unpublished / never published / published only elsewhere all fail closed (no store context =
#       status only); an older AsOf never overwrites a newer status or publication and Deleted is terminal; each reason
#       has its own cartRefusal (6/7/8, 404) and the 400 ProductUnavailable (28) lists every line with its reason; the
#       catalogue price is the variant's price in the LINE's currency (a single-SKU base price only in its own currency,
#       a removed variant none) — never a price in another currency (F9); the integer storefront discount equals the old
#       double rounding over 375 000 (subtotal, bps) pairs and rounds half away from zero (F10)
#   A3zz7 Unit · shipping quotes from server-built parcels (ADR-0080, audit A10; ParcelPackingTests + ParcelResolverTests
#       + ShipmentPlanTests + ShippingChargeTests): one parcel per origin — weights summed, the box the largest unit's
#       sides turned longest-first, height grown until the units' volume fits, an unknown field = the default parcel, a
#       tiny unit never shrinks it; the default origin is server configuration; lines group by their offer supplier's
#       warehouse (else the default origin) with the catalogue shipping unit, deterministically; the cart signature counts
#       product/variant/quantity only (order, split lines and prices don't); a quote for other contents or with no
#       signature is refused (30)
#   A3zz8 Unit · rate limits key on the real client (ADR-0081, audit B1 F-H/F-F; src/Gateway/tests: ClientIpSignatureTests +
#       RateLimitPolicyTests + GatewayAuthRateLimitTests + TrustedForwardedHeadersTests): the signed client-IP pair
#       verifies only fresh, for its own address and under the gateway's key (the storefront's test vector), is always
#       stripped, and the dev key is ignored outside Development (scripts/lib/client-ip.sh holds the same one); X-Forwarded-For
#       counts only from configured proxies (none configured = middleware off — ASP.NET would trust every peer); login,
#       register, convert-guest, verify-email, password-reset/*, mfa/challenge, mfa/step-up share the tight window (case /
#       doubled slashes can't dodge it); a per-account window on the normalised email (last case-insensitive key) or the
#       MFA session; IPv6 by /64; through the whole pipeline: 31 bad logins from shopper A don't block shopper B, a
#       browser's own X-Forwarded-For or a forged signature doesn't buy a new window, one account from 11 addresses is refused
#   A3zz9 Unit · browser security headers + cookie policy (ADR-0082, audit B3 F-G; src/Gateway/tests SecurityHeadersTests):
#       every gateway response (health + refused internal paths too) carries nosniff, Referrer-Policy, X-Frame-Options
#       DENY, Permissions-Policy and an allow-nothing CSP; HSTS only outside Development and only over https (direct or the
#       first X-Forwarded-Proto hop); the Blazor CSP allows its own wss:// circuit and no inline/eval script; an endpoint's
#       own header wins (X-Frame-Options excepted: antiforgery's SAMEORIGIN becomes DENY); the Admin's inline onerror fallback hash matches every inline handler in the .razor files;
#       cookies are Secure everywhere but Development (Cookies:Secure overrides) and a production host behind TLS
#       termination still marks a Secure=false cookie Secure, SameSite floored at Lax
#   A3zz10 Unit · storefront visibility (ADR-0083, audit B4 F-M; StorefrontVisibilityTests + StorefrontVisibilityProjectionTests
#       + CheckoutGateTests): only Active/Preview stores are ever shown; Preview opens only to a preview token; Active Public
#       open, Password needs a password token for the CURRENT password (a new hash = a new version), Private/InviteOnly
#       hidden (a preview token opens them); only Active+Public is indexable; the HMAC access token verifies only unexpired,
#       unforged, for its store + kind, from the comma-separated header, and fails closed without a key (dev key only in
#       Development); the access password is Argon2id (absurd parameters refused); an edit without a password keeps it;
#       Ordering refuses a hidden store as 21 and a locked one as 31, projects visibility from StorefrontConfigChanged,
#       fails closed (Private) for a message without it, never lets an older AsOf overwrite a newer copy and drops an
#       undated message once a dated one has applied (ADR-0100); the gateway
#       puts POST /api/catalog/storefronts/{id}/access in the tight auth window (RateLimitPolicyTests/GatewayAuthRateLimitTests)
#   A3zz11 Unit · portal sessions end for real (ADR-0084, audit B5 F-L/F-O; src/Admin/tests AdminSessionTests +
#       AdminIpAllowlistTests, src/SupplierPortal/tests SupplierSessionTests, the real portal hosts on a fake gateway):
#       /auth/login, /auth/logout and /auth/change-password without the form's antiforgery token are 400 (no login CSRF,
#       no forced sign-out); sign-out POSTs /api/identity/logout with the cookie's session token before dropping the
#       cookie; a session revoked at Identity signs the portal out on the next request; an operator-reset password
#       parks the session and opens the portal only after the change (mismatch / wrong temp refused); a non-admin
#       sign-in revokes the session it opened; Admin:AllowedIPs is open when empty only in Development, denies all in
#       Production (health probe still 200), '*' opens it, CIDR/IPv6/IPv4-mapped match, malformed entries fail the start,
#       and X-Forwarded-For counts only from a trusted proxy; the gateway puts PUT /api/identity/password in the tight
#       auth window (RateLimitPolicyTests/GatewayAuthRateLimitTests)
#   A3zz12 Unit · step-up MFA enforced (ADR-0085, audit B6 F-E): the StepUpGate PEP (StepUpGateTests) admits an
#       enrolled caller only with auth_time in the last 10 min (± 30 s skew; a future time is refused), refuses with 403
#       problem errorCode step_up_required (stale / no auth_time / no or unknown mfa posture) or mfa_enrollment_required
#       (posture "required"), lets posture "none" through with a security-log warning, honours StepUp:MaxAgeSeconds, and
#       its endpoint filter refuses before the handler; the gateway mints the mfa posture beside auth_time and drops a
#       session's cached introspection after a 2xx step-up / challenge / enrol-confirm, not after a failed one
#       (StepUpClaimsTests); TOTP VerifyStep names the matched step (TotpTests); secrets are AES-GCM sealed, user-bound,
#       tamper-evident, openable with a previous key, legacy plaintext readable, no dev key outside Development
#       (TotpSecretProtectorTests); the Admin's GatewayClient answers 403 step_up_required with the step-up dialog,
#       verifies the code and re-sends the same body + Idempotency-Key, re-prompts on a wrong code, gives the 403 back on
#       cancel or without a dialog, and leaves a permission 403 alone (StepUpGatewayClientTests); StepUpGate's category
#       is a security log (SecurityLogTests)
#   A3zz13 Unit · a long-lived dev stack stays usable (ADR-0087, audit C6 ops 18/19): the sample import is incremental —
#       a stored product matching its row is not changed, a changed title/price/attribute or a missing currency price is
#       applied and reported, and each variant is priced by its own SKU — variants loaded in another order change nothing,
#       an operator-made variant is never repriced (SampleDataImporterTests, audit E18); only POST /api/catalog/admin/import-runs uses the gateway's
#       5-minute catalog-import cluster (same destination as catalog), every other cluster keeps 30 s (GatewayConfigTests);
#       every service Database connection string (bare-run + Container) caps its pool, the caps add up to at most
#       max_connections − 60 (compose infra/db and Helm agree), and the Helm migrator + PgBouncer overlay carry a cap too
#       (ConnectionPoolBudgetTests)
#   A3zz14 Unit · the alert metrics the services emit (ADR-0089, audit C3; OpsAlertMetricsTests): a failing health check
#       records service_health_ready 0 and names the check, Degraded still counts as ready, a process without checks
#       reports 1 (the heartbeat); AddServiceHealth registers ONE publisher every 30 s; AddServiceBus adds the outbox
#       backlog sampler; a failed refund is counted with its reason label
#   A3zz15 Unit · Payments tenant binding (ADR-0091, audit D1; SupplierPayableTests + RefundReversalSplitTests +
#       OrphanPaymentRefundTests): a payout bank account is never approved by its creator or its last editor (a third
#       operator approves); a RefundRequested bound to another tenant reaches no payment (RefundFailed NoCapturedPayment,
#       nothing refunded) while one bound to the payment's tenant refunds it and records the refund under that tenant; an
#       orphan refund (ADR-0076) is requested and audited under the payment's tenant, not the host default
#   A3zz16 Unit · webhook secrets platform-only + account-bound (ADR-0092, audit D2 / money F18;
#       WebhookSignatureBindingTests + RbacAndTenancyTests): an account's payment takes only its account's secrets (old
#       or new during rotation), a platform secret only while that account has none of its own, never another tenant's
#       account secret; a platform-settled / legacy payment or a renewal attempt takes a platform secret or one of its
#       tenant's accounts'; a refused event (another tenant's account secret) books, publishes, records and attaches
#       nothing — success and dispute alike — and the owner's secret then books it once; an unknown intent is only
#       deferred; payment.webhook_secret.manage is platform-only: in no default role and refused in any role
#   A3zz17 Unit · admin tenant scoping + explicit platform staff (ADR-0093, audit D3; RbacManagementServiceTests +
#       SupplierClaimAuthTests + StepUpClaimsTests + RmaRefundAttributionTests + RmaRefundTaxTests +
#       SupportOrderOwnerBackfillTests): a built-in role's permissions cannot be edited and a role of another tenant
#       cannot be assigned (nothing changes, no claims bump); only the platform_admin claim (or master) acts for another
#       tenant, never the admin role; the gateway mints platform_admin only for an Identity-reported platform principal
#       (not for a tenant admin, not for an older Identity); an RMA refund request carries its order snapshot's tenant
#       (none for an unbackfilled snapshot); support-order-owner sends a tenantless snapshot even for a guest order
#   A3zz18 Unit · refunds of disputed / charged-back / voided payments refused (ADR-0094, audit E1 / money F2;
#       RefundRefusalTests): a Disputed or Chargeback payment's refund fails PaymentDisputed (4) with the operator's reason
#       and never reaches the provider, a Voided one fails NoCapturedPayment ("voided"), a won dispute makes it refundable
#       again; a concurrency failure or a 23505 on IX_JournalEntries_DisputeReference is a lost webhook race (another
#       constraint is not), answered 409
#   A3zz20 Unit · Stripe processing fees (ADR-0097, audit E4 / money F24; ProcessingFeeTests): the adapter reads the fee from
#       the latest charge's expanded balance transaction (a missing one is an error, never a zero fee); the sale books
#       Dr fees / Cr cash once and balances; a refund never touches the fee lines. Integration (A4–A6, DropshipRedeliveryTests +
#       OrderStatusConcurrencyTests): a dropship redelivery resumes the committed Pending SupplierOrder and submits under one
#       idempotency key; an RMA refund of a Delivered order sets Refunded / PartiallyRefunded (money F16, F22)
#   A3zz22 Unit + static · low-severity security (ADR-0099, audit E6 / security F-C F-Q F-D F-I F-J): Stripe saved-card ownership
#       (SavedCardOwnershipTests, fake HTTP handler: a method attached to another customer or to none is refused); `docker compose
#       config` publishes kafka/kafka-ui/loki/tempo/mimir/pyroscope/otel/grafana on 127.0.0.1 only, and the prod overlay refuses to
#       render without RABBITMQ_PASSWORD / GRAFANA_ADMIN_PASSWORD; the Helm prod render has NetworkPolicies (default-deny + allow-lists),
#       no guest/guest, RABBIT_PASSWORD from the Secret on every service + Notifications, and fails without rabbitmq.credentialsSecret
#   A4lr Integration · email-keyed /me surfaces + email change (ADR-0099, audit E6 / security F-C F-Q; EmailKeyedMeSurfaceTests on the
#       Phase 4 fixture, AdminUserManagementTests, SpineTests): each of the nine /me routes (entitlements, usage + autoload, usage-charges
#       + detail + pay, subscriptions + detail + pay) is 403 email_unverified for an unverified email and passes the gate for a verified
#       one; UserEmailChanged (published only when the OLD email was verified) re-keys entitlements, usage balances and subscriptions to
#       the new address, once, leaving nothing under the freed one; the anonymous Catalog ping is mapped only in Development / opt-in
#   A3zz21 Unit · every admin mutation endpoint records an audit entry (ADR-0098, audit E5 / money F19, security F-P, messaging F4;
#       AdminMutationAuditGuardTests): scans the service endpoint sources for POST/PUT/PATCH/DELETE routes of an admin group
#       and requires the handler to reference the audit recorder; the few exceptions (object-store upload, dev bootstrap, a
#       signed preview link, change requests audited in their service) are listed with a reason, and a stale exception fails
#   A3zz23 Unit · read models keep the newer version (ADR-0100, audit E7 / messaging F6; ProjectionVersionTests): an
#       incoming version applies when nothing is held or it is not older (ties apply), an older one never; an unversioned
#       message applies only to an unversioned copy and never clears a held version; times compare as Postgres stores them
#       (UTC whole microseconds), so a redelivery with 100 ns ticks ties with its own stored copy
#   A3zz19 Unit · subscriptions renew, cancel and refund safely (ADR-0096, audit E3 / money F13 F14 F21, D2;
#       SubscriptionRenewSafetyTests + SubscriptionDunningTests + EntitlementRevocationTests): an operator renew of a period
#       that has not ended is NotDue without billEarly (nothing attempted) and charged once with it; a cancelled
#       subscription is never charged (operator or dev renew); the operator's audit runs right before the ONE save that
#       commits the renewal + its ledger entry, nothing saved after; a new attempt cancels the earlier 3-D Secure intent
#       (void-{key}, attempt Cancelled), settles the period from one the provider says already succeeded (no second
#       charge) and charges nothing while one is still processing (PastDue Error); a success for a closed period (settled
#       elsewhere / cancelled) is booked as renew-{id}-late-{attempt} + a Renewal Payment and refunded once through the
#       real refund consumer (derived refund id, Cancellation, orphan audit, ledger balanced, subscription still Active,
#       redelivery books nothing); a full refund of a recurring order cancels every subscription of the order, voids an
#       open intent, publishes EntitlementsRevoked (whole order) + audits each; a partial refund changes nothing; a lost
#       chargeback of a renewal cancels only its subscription and revokes only its line, once; Entitlement cancels the
#       whole order's access or only the named line, never another order's / tenant's, idempotently
#   A3zz25 Static + live · storefront UX/SEO/a11y (ADR-0105, audit E14; src/Storefront/scripts/check-messages.mjs + e2e/storefront-ux-seo-a11y.spec.ts):
#       every locale carries every `en` key and every namespace a client component uses is in i18n/client-namespaces.json
#       (the root layout sends the browser only the light ones, the account/checkout/orders/privacy segments add the heavy ones); the spec pins the themed translated 404, the skip link + single <main>,
#       reduced motion, home/search/landing metadata + canonical (search noindex,follow), the sitemap INDEX listing every
#       Active+Public product with its real lastmod, and no CSP violation / missing message on the key pages
#   A3zz24 Unit · admin UI safety (ADR-0104, audit E13; src/Admin/tests AdminPermissionsTests + ResxCompletenessTests): the
#       operator is offered refunds / subscription renew+cancel / role management only with payment.refund /
#       subscription.manage / rbac.role.manage (platform-only keys need platform staff; an unreadable answer denies and is
#       re-asked; read once per circuit); every admin string key exists in all 6 locales (no allowlist since audit
#       E19 — see A3zz28); live: e2e-admin/destructive-confirm.spec.ts (Catalog Delete, Xero mapping Delete,
#       Subscriptions Cancel arm to a "Confirm?" and disarm on focus loss) runs with the L20 admin specs
#   A3zz26 Static · test hygiene (audit E15; scripts/check-test-hygiene.sh, also run by the unit lane as TestHygieneTests):
#       the GENERATED TEST INVENTORY at the end of this checklist names every *Tests.cs class (by project + the stage that
#       runs it) and every Playwright spec, and is current (`--write` regenerates it; a stale one fails); no Playwright
#       spec has a fixed `waitForTimeout` unless the line says `// e2e-sleep-ok: <reason>` (an observation window or a
#       known TTL) — waits are conditions (e2e-support/settle.ts, e2e-admin adminLoaded(), expect.poll); no C# test reads a
#       MassTransit harness list synchronously (`.Consumed|Published|Sent.Select<T>(…)` can deadlock against the harness's
#       inactivity cancel — audit E18): the async SelectAsync<T>/Any<T> API only
#   A3zz27 Unit · untested parts get tests (audit E15): every consumer and saga has a test — named in one, or listed in
#       ConsumerTestCoverageGuardTests' CoveredThrough (a test driving it end to end, evidence checked) / Exempt with a
#       reason; the CLI (src/Cli/tests CliTests: the built tool against a fake gateway — login stores the session token
#       owner-only, MFA challenge with one cookie, refused login saves nothing, whoami/commands present 3c_session,
#       logout revokes + deletes, missing input exits 2 before any request, option parsing); the Notifications worker
#       (src/Workers/Notifications/tests AccountAndSupportEmailConsumerTests: verification / reset / ticket / RMA emails
#       to the event's address with the storefront link, pong sends nothing); consumer tests ReturnedGoodsValuedConsumerTests
#       (restock reverses / storage writes off the NET accrual pro rata, capped, per store, once, revision swap),
#       RefundPostingConsumerTests (one balanced Xero journal per refund, once; a Xero failure is a Failed run),
#       EuDistanceRenewalConsumerTests (a cross-border renewal counts once + is announced), FulfillmentConsumerTests
#       (OrderDelivered closes the order's shipments; a duplicated store gets the source's carriers once) and
#       WorkflowProjectionConsumerTests (run upsert, one registry row per service job)
#   A3zz28 Unit · portal i18n completeness (ADR-0104 amendment, audit E19; src/Admin/tests ResxCompletenessTests +
#       src/SupplierPortal/tests SupplierResxCompletenessTests, rules shared in src/Admin/tests/ResxLocaleChecks.cs): in
#       BOTH Blazor portals every English key is present and non-empty in de/es/fr/yue/zh, no locale keeps a dead key, the
#       composite-format placeholders ({0}, {1:N0}) match the English text, the checked locales are exactly the shipped
#       resx files, and the supplier portal's language switcher (Localization:SupportedCultures) offers every one of them;
#       live: e2e-admin/i18n-locales.spec.ts (Suppliers, Orders + Ledger filters in de/fr/zh) and
#       e2e-supplier/supplier-i18n-locales.spec.ts (switcher lists 6; My details, Warehouse, Orders in de/es/yue) run with
#       the L20 specs — translated text from the resx, no English fallback, no horizontal overflow
#   A4rt Integration · Valkey spans on StackExchange.Redis 3 (audit E17, ADR-0107; RedisTracingTests, real Redis): with
#       Telemetry:Redis:Tracing on, a SET issued inside a trace through the production AddRedis + AddServiceTelemetry wiring
#       yields one span from the beta instrumentation's source, in the issuing trace (the beta is built against 2.x)
#   A4  Integration · spine: outbox atomicity, durable redelivery, inbox idempotency
#       (every fixture's teardown also fails the run if a test left a service host running —
#       TestHostTracker; the check below treats an xUnit 'Cleanup Failure' as a failure)
#   A4a Integration · bus startup (BusStartupIntegrationTests, own broker each): a publish right after host start
#       on a FRESH broker reaches the consumer (queue bound before StartAsync returns; bus health already
#       Healthy); a host started before its broker keeps retrying, then starts and consumes once the broker is up
#   A4b Integration · renewal + usage tax (ADR-0063 P4, RenewalUsageTaxTests): an AU GST subscription bought through
#       checkout snapshots its tax terms and its renewal posts net 2000 + GST 200 (== checkout's) to the store's
#       accounts with the gross 2200 unchanged; an EU VAT renewal extracts 347 of 1999; the rate in force at the
#       renewal applies, not the purchase rate; a destination-exempt line and a 0% store renew with no tax line;
#       a US-style EXCLUSIVE subscription bought through checkout (8.25%: first period 1000 + 83) renews at
#       1083 posting net 1000 + tax 83 (== checkout's) with the history row at 1083, exempt/0% exclusive renewals
#       add nothing, two exclusive stores sharing a currency add their own rate (83 / 89); two stores sharing a
#       currency each book their own tax; usage overage + auto-load split net + tax (inclusive) and ADD it
#       (exclusive: 1000 → 1083, 1999 @ 6% → 2119); the cart preview's renewals[].taxAdded is true only on an
#       exclusive store with a rate and not for a destination-exempt ship-to; trial balance 0; an OSS subscription
#       (German 19 % store, non-EUR, shipped to France) checks out at FR 20 % (200 of 1200), carries scheme Oss + FR to
#       Payments and its renewal books FR's 200, not DE's 192 (ADR-0063 § 16 OSS renewals) — on tax.store-{id}.oss.FR, checkout
#       included, none on the store's own tax account; two half refunds of the order + a refund of the renewal net that OSS
#       account to 0 (ADR-0063 § 16, per-destination OSS tax accounts); a Domestic
#       subscription (German EUR store, inclusive, sold to France under the threshold) renews at FR 20 % (198 of 1190) once
#       a prior-year row over EUR 10,000 reaches Payments' copy (EuDistanceSaleRecorded), and the renewal itself adds a
#       running-total row in Ordering (renew-{id}-2, FR, net 992) that reaches Payments' copy (ADR-0063 § 16, OSS
#       threshold crossing) — on tax.store-{id}.oss.FR (payment FR:198, none on the store's account), and its refund
#       nets that account to 0 (negative control: a seller under the threshold books 190 on the store's account)
#   A4c Integration · renewal dunning + quantity (owner decisions 2026-10-27, SubscriptionRenewalDunningTests): a
#       2-unit subscription with a permanent 25% promotion on an 8.25% exclusive store previews 1500 "+ tax", is
#       stored at 1500 × qty 2 (was 500), and renews at 1624 posting the same 124 tax checkout added; a RequiresAction
#       renewal (real Postgres + outbox) commits PastDue with the period unmoved and no entry, delivers
#       SubscriptionRenewalActionRequired (2165) over RabbitMQ, and its retry uses a fresh key (-a1) for the same 2165
#       and renews once (tax 165); a declined renewal on an inclusive store duns without advancing or posting; a
#       subscription started at a sub-microsecond tick and dunned in the SAME DbContext (key from the tracked
#       aggregate) is retried from a reload under the same period key (+ -a1) for 2165 with one pinned amount;
#       DUNNING: the nightly runs on days 1, 3, 7 retry with keys -a1..-a3 at the pinned 1083, then cancel, and
#       SubscriptionPaymentFailed ×3 (next retry day 1/3/7) + SubscriptionCancelledForNonPayment arrive over RabbitMQ;
#       the customer pays over HTTP (GET /me/subscriptions/{id} shows 2200 due / Failed; POST …/pay needs an
#       Idempotency-Key, 404 for another customer, a replayed key books once, then 409); a RequiresAction attempt
#       settles once from /dev/simulate-payment (delivered twice), posting 1083 with tax 83, trial balance 0
#   A4d Integration · EU OSS checkout (ADR-0063 P1b, EuOssCheckoutTests, a fresh tenant = seller per test): a German
#       inclusive store under the threshold charges German VAT on a French sale (12399 gross, 1980 VAT) and the
#       confirmed order writes its EuDistanceSale row (net 10419, Domestic); over the threshold the same cart is
#       12399 with French VAT 2067 under OSS (every line + shipping at 2000 bps, Σ == TaxMinor); the sale that takes
#       the current year over is itself OSS (Italy 22 % added: 2310); a domestic sale and a store with no
#       jurisdiction charge as before and count nothing; trial balance 0 throughout. Per-line destination (ADR-0063
#       § 16): a book shipped home + an e-book billed to France (OSS) carry 1980 German + 2000 French VAT, shipping
#       German, and only the e-book counts (one EuDistanceSale row, FR, net 10000); a cart split between Austria
#       (goods + shipping) and Italy (e-book) below the threshold charges 2945 as before and writes two rows (AT
#       10499, IT 5000). Territories: goods shipped to a 35001 (Canaries) address are an export — 12399 charged with
#       0 VAT, scheme Export, line + shipping OutsideEuVatArea, no EuDistanceSale row; goods to a BT1 postcode are XI —
#       UK 20 % added under OSS (2100) and one row under XI (net 10499); every running-total row is published
#       (EuDistanceSaleRecorded) and lands in Payments' copy (ADR-0063 § 16, OSS threshold crossing)
#   A4e Integration · renewal + usage refunds (renewal_usage_refund_path, RecurringChargeRefundTests): a settled
#       renewal's Payment shares its order with the checkout payment (filtered unique index, real Postgres), admin
#       GET /admin/subscriptions/{id} shows its chargeReference + tax 83, POST /admin/refunds with chargeReference
#       refunds 1083 and every account (tax.store-… included) nets to 0 with the checkout payment untouched and the
#       order still Confirmed after a later order refund; /dev/simulate-chargeback on a renewal intent books
#       renew-…:chargeback (GST 200), never {orderId}:chargeback, and the order is not badged Disputed; a usage
#       charge (no order) is refunded 500 + 583 by reference with its own tax 38 + 45 = 83; trial balance 0
#   A4f Integration · usage charge outcomes over the broker (usage_charge_failure_feedback + ADR-0063 P4b,
#       UsageChargeFeedbackIntegrationTests, Payments + Usage on one RabbitMQ): an auto-load Usage publishes is settled
#       by Payments and UsageChargeSettled reaches Usage through both outboxes (charge Settled, entry posted, no hold);
#       a DECLINED top-up (real Postgres, scripted rail) delivers UsageChargeFailed and Usage takes the 100-unit credit
#       back and holds the balance (Unpaid); the day-1 retry (fresh key -a1, the same pinned 500) settles and Usage
#       re-grants the credit and releases the hold
#   A4g Integration · refund line attribution (ADR-0063 P5, RefundAttributionTests, real bus): an OrderConfirmed
#       with line ids projects into Support; a customer RMA of 1 of 2 keyboards publishes RefundRequested and (via
#       Payments) RefundCompleted with [that line, 1, 4650] + shipping 0 + kind Return; an admin whole-order RMA
#       attributes every line (9300 + 1900 == 11200); an admin POST /admin/refunds carries no lines, kind
#       PriceReduction; trial balance 0. ADR-0077: on a tax-exclusive order an admin whole-order RMA refunds the goods
#       WITH their tax (94340 of 94864, lines 89250/4250 + 5090/242), a customer RMA of one mouse refunds 1697 incl. 81
#       tax, an inclusive order's RMA refunds the line's value unchanged (85000 incl. 4250); in each the refund entry
#       debits exactly the credit note's tax / shipping / net
#   A4i Integration · audit chain over Postgres (audit_chain_timestamp_precision, AuditChainPostgresTests, Entity's
#       entity."AuditEntries"): entries recorded at …54.1755249 come back at …54.1755240 with the same hash and the
#       chain verifies (0 legacy); pre-fix rows (hashed at 100 ns) come back TRUNCATED (…249/…244 → …240, never
#       rounded — the legacy window rests on it), verify with 2 legacy rows, and a new entry chains onto them; a
#       stored time moved by 1 µs in SQL breaks the chain at that row
#   A4h Integration · refunds need payment.refund through the real PDP (RefundPermissionTests, Phase4 with an
#       in-process Identity every service host routes its PEP to; every caller carries role=admin): Finance and
#       Support refund by order and by chargeReference (202); Ops and Merchandiser are refused 403 problem+json on
#       both and a Denied payments.refund.request audit entry reaches the Audit projection, and the refused
#       Idempotency-Key then succeeds for Finance (nothing stored); a staff user with no role and an unknown sub are
#       refused; the bootstrap admin (MasterGlobal + Administrator) still refunds; Ops' instant RMA refund and its
#       approval are refused (Denied support.rma.admin_refund / support.rma.approve, the RMA stays Requested) while
#       its return REQUEST is accepted, and Support's approval reaches RefundIssued with the trial balance 0;
#       GET /me/permissions lists payment.refund for Finance and Support, not Ops, nothing for an unknown user. The other refund suites (A4e,
#       A6d, RefundIdempotencyTests …) refund as the seeded bootstrap admin; since ADR-0091 every refund names a seeded
#       payment of the caller's tenant (an unknown order is a 404)
#   A4j Integration · saved default business identity (ADR-0063 P3b): over HTTP (ProfileBusinessIdentityEndpointTests)
#       GET /me/business-identity is 204 until a PUT stores the identity normalized (DE123456789 / DE, scheme a
#       NUMBER, also on GET /me), a PUT without a tax ID drops the old one, DELETE clears it; six malformed bodies
#       are 400 problem+json naming the field (field + errors key) and leave the saved one untouched; no claims →
#       401, another member sees and deletes nothing of it. FORCE RLS as a NON-superuser role
#       (IdentityBusinessIdentityRlsTests): the owning tenant saves/reads/clears it, another tenant's scope can
#       neither read nor overwrite it (0 rows), and with no scope a read is empty and an update touches nothing
#   A4k Integration · saved card billing address (mem_2, SavedCardBillingAddressTests, Phase3 Payments over Postgres):
#       a card saved with an address lists it normalized next to one without; PUT replaces and DELETE clears one
#       card's address without touching the other's; UpdatedAt reloads at µs precision; four malformed addresses
#       are 400 problem+json naming the field and leave the saved one; a card saved with a malformed address is
#       refused as billingAddress.country and not saved; another member's PUT/DELETE and an unknown card are 404,
#       no claims is 401. FORCE RLS as a NON-superuser owner with the REAL migrations (SavedPaymentMethodsRlsTests,
#       ADR-0024 amendment 2026-11-07): through PaymentsTenantScope the owning tenant writes/reads/updates its card,
#       another tenant reads nothing, updates 0 rows and cannot insert for it, no scope reads nothing and an insert
#       is rejected, platform scope reads, and inside an open (outbox) transaction the scope applies to it and is gone
#       after the commit
#   A4ku Integration · auto top-ups and the saved card over the broker (jobmgr_3_settlement,
#       UsageAutoLoadSavedCardIntegrationTests, Payments + Usage on one RabbitMQ): a top-up for a vault with no email and
#       no default card is skipped (Payments: Skipped, no attempt, no entry; Usage: credit back to 0, paused, no hold);
#       making the card the default over HTTP as the customer records the vault's email and publishes
#       CustomerPaymentMethodReady, Usage resumes and tops up, and Payments charges THAT card and settles it (credit 100);
#       the card read runs set_config('app.tenant_id', <tenant>) in the same transaction as the query (RLS-ready). The
#       other auto-load suites (A4b, A4f, UsageAutoLoadTests, UsageChargeRevenueTests) seed a default card
#   A4kv Integration · the usage pay page over HTTP + the broker (usage_charge_pay_page, UsageChargePayPageIntegrationTests,
#       Phase4): a declined top-up reaches Usage (credit 0, Unpaid); GET /me/usage-charges lists it (kind a NUMBER,
#       amount due 500, reason Failed); another customer gets 404 on GET and POST; a POST without Idempotency-Key is 400;
#       paying returns outcome 1 / Settled, the replayed key the same answer with no second attempt, a new key 409;
#       Usage re-grants the 100 credit and lifts the hold; the attempts are Initial + Customer, keys {ref} and {ref}-a1,
#       both 500, one journal entry
#   A4ko Integration · Kafka stream trace (ADR-0034 amendment, StreamKafkaTraceIntegrationTests, bitnamilegacy/kafka:3.9):
#       a fact staged inside a request, relayed later with no ambient trace through the REAL Kafka producer, is consumed
#       by KafkaStreamConsumerService and the handler runs in the REQUEST's trace (publish + process spans its children)
#   A4kq Unit + Integration · Kafka stream lane hardening (audit F8, ADR-0034 amendment, StreamLaneHardeningTests): a
#       transient handler error retries then succeeds; a persistent one dead-letters after N attempts and is not marked
#       processed; the outbox claim is a FOR UPDATE SKIP LOCKED lease — 3 concurrent relays publish 20 rows exactly once,
#       a claimed-but-unpublished row returns after the lease; durable (EF) dedupe survives a restart
#   A4kp Integration · security logs through the real Identity API (SecurityLogIntegrationTests, Phase2): 4 wrong passwords,
#       the 5th locks out, a correct password while locked is refused, an unknown account fails — each a "Security:" line
#       under the AuthService category with the user id, never the email
#   A4kw Integration · payment customers under FORCE RLS (payment_customers_rls, PaymentCustomersRlsTests, NON-superuser
#       owner + the REAL migrations, ADR-0024 amendment revised 2026-11-15): the owning tenant reads its vault; another
#       tenant reads nothing, updates 0 rows and cannot insert for it; no scope reads nothing, an insert is rejected and a
#       vault saved after its scope ended is a DbUpdateConcurrencyException; platform scope reads; PaymentCustomerVault
#       finds the existing vault without a provider call and saves the learnt email, and opens tenant B's own vault;
#       CheckoutInstrument (AuthorizePaymentConsumer) finds vault + card in the order's tenant inside an open
#       transaction and nothing in another; DefaultSavedCard finds the default/owned card in its tenant only
#   A4kx Integration · payment-customer email backfill under FORCE RLS (payment_customer_email_backfill,
#       PaymentCustomerEmailBackfillRlsTests, NON-superuser owner + the REAL migrations): a vault with no email learns
#       it in the command's tenant scope, CustomerPaymentMethodReady is announced and DefaultSavedCard then finds the
#       card by email; a known email is left alone and nothing announced; inside an open (outbox) transaction the email
#       is recorded and a redelivery is a no-op; a command naming another tenant reaches no vault; the tool's
#       PaymentsVaultSource lists tenants in platform scope and each tenant's vaults in its own scope
#   A4ky Integration · two-tenant checkout settlement under FORCE RLS (settlement_account_tenant,
#       CheckoutSettlementTenantRlsTests, NON-superuser owner + the REAL migrations, the real consumer inside the EF
#       consumer outbox): tenant B's checkout settles on tenant B's polar account and charges B's vault + card; tenant A's
#       on A's stripe account; negative controls — the same B order without a tenant resolves in the host default (A):
#       synthetic stripe, no vault (RLS hides B's), a warning; tenant A naming storefront B never reaches B's account
#   A4kz Integration · shipping charged from Fulfillment's recorded quote (ADR-0071/0080, ShippingQuoteCheckoutTests, Phase3
#       + a lazy Fulfillment host on the same broker): POST /cart/shipping-quotes (Ordering builds the parcel, Fulfillment
#       records every rate over the bus) returns its quoteIds (EUR asked → EUR 2150 for the default 500 g parcel from the
#       default AU origin); a crafted next-door origin + 1 g parcel in the body changes nothing, and Fulfillment's
#       client-parcel POST /shipping/quote records nothing (quoteId null — also ShippingQuoteEndpointTests); 3 × a 1.2 kg
#       300×200×100 variant of a Warehouse offer ships as ONE 3.6 kg 300×200×300 parcel from its supplier's warehouse
#       (Hamburg → Berlin, 1550) and the row records the weight + cart signature; a two-origin cart pays both quotes
#       (standard 1550 + 2150, express 2350 + 2950); a quote taken before a unit was added is refused (30) and a re-quote
#       charges; a quote with no cart signature is refused (30); checkout with that quoteId charges 2150 and IGNORES a tampered selectedShippingAmountMinor=1; a
#       client amount without a quote is refused (8); an unknown / other-storefront / other-destination quote is refused
#       (8), an expired one (9), an AUD quote on a EUR cart (18, never converted); with no quote the flat fallback is
#       per currency (EUR 499, JPY 500, KWD 1500), and a currency without one needs a quoted rate (20). MoneyFlowTests /
#       PromotionMatrixTests select their shipping the same way (Phase3Fixture.SeedShippingQuoteAsync)
#   A4la Integration · checkout + cart preview sell only for a REAL storefront of the tenant (ADR-0072, audit A2,
#       StorefrontTrustTests, Phase3): an unknown store → 400 checkoutBlock 21 on checkout AND /cart/summary (never 0 %
#       tax), another tenant's live store → 21, a not-live store → 11; a body/query storefrontId disagreeing with the
#       gateway header never wins (header store's catalogue price + 10 % tax charged, the private store's offer price
#       and 50 % discount ignored); behind the synthetic default header the body id is used only when it is a live store
#       of the tenant (none → 4, unknown/foreign → 21, closed → 11); a valid store's totals and tax are unchanged
#       (inclusive 20 % → 1750 of 10499, exclusive 8.25 % → 866, gross 11365). Phase3Fixture seeds a real default store
#       and stamps it as the gateway would for a request with no store header
#   A4lb Integration · durable checkout timeout sweep (ADR-0073, audit A3 / messaging F1, CheckoutExpirySweepTests, Phase3):
#       a coupon checkout survives an Ordering RESTART inside its window and the restarted host's checkout-expiry sweep
#       still times it out (attempt Cancelled, coupon hold Released, saga finalized, zero trial balance); the sweep
#       re-sends an expiry only after its resend interval and counts as stuck a saga whose expiry was sent > the grace ago; a held advisory lock
#       (another replica) makes a run skip untouched; an AwaitingPayment attempt with NO saga is only counted
#       (ordering_checkout_orphan_attempts), never auto-cancelled
#   A4lc Integration · checkout idempotency (ADR-0074, audit A4 / money F23 + messaging F14, CheckoutIdempotencyTests,
#       Phase3 + a second Ordering replica): a retry with the same Idempotency-Key re-attaches — same order + intent,
#       Idempotent-Replayed, ONE Payment and ONE sale, a placed order replayed; a concurrent double submit with one key
#       answers both with one order and one Payment; with different keys (or none) the cart is checked out once (the
#       loser gets CartEmpty / CheckoutInProgress, never Payments); a lost Payments answer is a retryable 503 (orderId,
#       Retry-After, never "nothing was booked") and the same-key retry re-attaches with no second charge; a refused
#       authorization is a 402 that cancels the attempt and restores the cart, the spent key is 409 CheckoutClosed; a new
#       key on a new cart is a new order; a malformed key is a 400 (checkoutBlock 22)
#   A4ld Integration · a webhook racing the authorization (ADR-0075, audit A5 / messaging F3, EarlyWebhookRaceTests, real
#       Postgres + the real consumer inside the EF consumer outbox; MoneyFlowTests): the provider double delivers the
#       success webhook from INSIDE its authorize call — the Pending Payment is already committed (no intent yet), the
#       event is Deferred and not recorded, the redelivery books one sale + one PaymentSucceeded and a duplicate is a
#       no-op; with the order id echoed (Stripe metadata) it is booked on its first delivery; over HTTP an unknown
#       intent is a 409 problem+json, parked, not inbox-recorded
#   A4le Integration · a payment after the checkout timed out is refunded (ADR-0076, audit A6, MoneyFlowTests): the
#       expiry cancels the checkout, Payments voids its payment, the late success (delivered twice) books ONE sale and its
#       full refund (derived refund id, trial balance 0), the attempt stays Cancelled and no order is materialized; an
#       admin cancel of a DELIVERED order is refused (409, 2 PaidOrderNotCancellable) and never reaches Payments
#   A4lf Integration · an inclusive store books shipping income net of its VAT (ADR-0077, audit A7, MoneyFlowTests): a
#       20 % inclusive checkout of 12000 + 600 shipping sends Payments shipping 500 and tax 2100, and the sale credits
#       revenue 10000, shipping 500, tax 2100
#   A4lg Integration · stock held at checkout (ADR-0078, audit A8, StockReservationTests + ReservationServiceTests, Phase3
#       + Phase4 with real Ordering/Fulfillment/Payments): two concurrent checkouts for the last unit — one is held, the
#       other 409 OutOfStock (checkoutBlock 26, shortages) with no attempt, no Payment and its cart unchanged; paying
#       consumes the hold (on-hand and reserved down, reservation Confirmed, shipment); a timed-out checkout gives its
#       stock back (OrderCancelled → Released); the expiry sweep gives back lapsed holds only (a live one and a paid
#       order's pinned hold stay), skips while another replica holds its advisory lock, and a reservation after its
#       release (tombstone) holds nothing; a paid order whose stock was counted away is put on an Inventory hold and
#       OrderStockShortfall is published — never shipped short — releasing it while still short re-holds, after a
#       restock it fulfils; dropship/digital lines hold no stock; reserve is all or nothing across lines
#   A4lh Integration · product sellability (ADR-0079, audit A9, ProductSellabilityCheckoutTests, Phase3 with real
#       Catalog + Ordering over the bus): a product made + published through Catalog's admin API sells; inactivating it
#       (PUT status 2) refuses a line already in the cart at the summary and at checkout (400 checkoutBlock 28,
#       unavailableLines reason 1, nothing recorded) and at add-to-cart (404 cartRefusal 6); unpublishing refuses it on
#       that store (reason 3 / 7) but it still sells where it is published; never-published = 7; deleting refuses it
#       (reason 2 / 8), deactivates its offers in Catalog and Ordering, and a later stray Active never revives it; a line
#       that lost its price in the cart currency is 400 NotPricedInCurrency (29, unpricedLines), not charged in another
#       currency; POST /admin/products/republish-facts (202, async batch chain) restores copies that predate the facts and
#       the product sells again
#   A4li Integration · storefront visibility (ADR-0083, audit B4; StorefrontVisibilityCatalogTests, Phase2 +
#       StorefrontVisibilityCheckoutTests, Phase3): an Active Public store's config is 200 + indexable; a Private/InviteOnly
#       store is 404 on the public config, storefront-scoped search and product page and its unlock route, until an
#       operator's preview link (then 200, not indexable); a Password store's config is 403 {storefrontId, name}, search
#       404, a wrong password 401, the right one a token that opens config + search, an edit without a password keeps it
#       and a NEW password revokes the token; a Preview store is 404 without its link and a Draft has none; checkout +
#       /cart/summary refuse a private store as 21 (a password token is no key; a preview token is), a password store as
#       403 31 without a token for its current password (old version, other store, forged key refused), a preview store
#       without its token as 21; add-to-cart on a hidden store is 404 cartRefusal 9; Catalog projects visibility +
#       access version + AsOf into Ordering, and republish-facts repairs a copy from before the fields
#   A4lj Integration · alert metrics on Postgres (ADR-0089, audit C3; OpsAlertMetricsIntegrationTests, Payments migrations):
#       the trial balance is 0 per currency and reports +100 after a lone debit written with the balance trigger off
#       (payments_ledger_imbalance_minor); the outbox backlog counts only due messages (not ones scheduled for later)
#       and ages the oldest
#   A4lk Integration · scheduled jobs are single-flight across processes (ADR-0090, audit C4; JobRunLockTests, Postgres):
#       while one executor holds a job, a second process firing it skips (the body never runs, no run row) and a different
#       job still runs; the lock is released when the run ends so the next tick runs. CI's helm lint step also asserts the
#       prod render fails without database.passwordsSecret, renders no _dev password, has startup/liveness probes and only
#       renders PDB/HPA when asked
#   A4ll Integration · Payments admin bound to the caller's tenant (ADR-0091, audit D1; PaymentsTenantBindingTests, Phase4
#       with the in-process Identity PDP): a NON-platform tenant-B admin (membership + built-in role in B) gets 404 on
#       tenant A's order + charge refunds, payment-account readiness/update/lifecycle, payout bank-account
#       update/approve/reject and subscription detail/renew/cancel, 403 tenant_forbidden when it names tenant A (ledger
#       entries/balances, payment-account list/create, bank-account list/create, instructions, subscriptions), and never
#       sees A's store postings (entries, balances, chart 404) — nothing of A's moves; tenant A's own admin and master
#       staff acting for A (CanActForTenant) see A's books/accounts/subscription and refund A's order and charge, executed
#       AND audited under tenant A; the host default tenant's admin does not see A's books; four-eyes end to end (creator
#       and re-keying editor get 403 four_eyes_required + a Denied audit entry, a third operator approves). The backfill
#       (PaymentTenantBackfillTests) migrates a scratch DB to the migration before PaymentTenantBinding, writes the old
#       shape, migrates: renewal → subscription's tenant, usage charge → its charge's, subscription order → the
#       subscription's, storefront payment → its payment account's, else the seeded default; refunds → their payment's
#       (by intent, else the order's), else default; storefront projections → payment account's, else NULL; no zero
#       tenant and no zero column default left
#   A4lm Integration · webhook secrets platform-only + account-bound (ADR-0092, audit D2; WebhookSecretAdminTests +
#       WebhookSecretAccountBindingMigrationTests + WebhookRegistrationSyncTests, Phase4 with the in-process Identity PDP):
#       a tenant admin (another tenant's, and the default tenant's non-platform admin) gets 403 permission_denied on
#       list/register/deactivate — before the step-up, stale or fresh — and changes nothing (Denied audit); a platform
#       admin registers and deactivates after a step-up, each audited (an account's secret under its account's tenant);
#       an account binding needs an account of that provider (400 otherwise); through /webhooks/stripe a success for
#       tenant A's account payment signed with tenant B's account secret is 202 and books nothing, A's secret books it,
#       rotation keeps the old secret working until it is deactivated (then 400); activation binds its auto secret to
#       the account and suspension retires it; the migration binds "auto: {Name} activated" secrets to the one
#       registered account of that name + provider and leaves the rest platform secrets, active
#   A4ln Integration · admin surfaces bound to the acting tenant (ADR-0093, audit D3; AdminTenantScopingTests, Phase4
#       with the in-process Identity PDP + OrderingAdminTenantScopingTests, Phase3): a NON-platform tenant-B admin gets
#       404 on tenant A's product (get/delete), storefront (readiness/pause/products), roles (set permissions/delete),
#       memberships (assign/remove), RMA (deny/approve) and admin refund of A's order, and on A's order (detail/cancel —
#       not cancelled); never sees A's products/RMAs/orders in its lists; 403 tenant_forbidden naming tenant A (products,
#       storefronts, settings, offers, promotions, storefront create, RBAC roles/create/effective permissions, RMAs,
#       orders, coupon usage, and the BindAdminTenant services: Fulfillment locations list/create, Audit, Marketing
#       campaigns) and on the import (host default tenant); platform staff (platform_admin claim) acting for A see A's
#       products, storefronts, roles, RMAs, locations and orders and cancel A's order; an Ops member is refused RBAC
#       (permission_denied); a tenant-A role assigned to a tenant-B membership is 409 role_tenant_mismatch even for
#       platform staff; a built-in role's permissions are 409 role_locked; tenant A's admin refunds its own order via an
#       RMA, executed under tenant A, and an order Support knows as A's whose payment is another tenant's is NOT refunded
#       (RMA ends RefundFailed, the payment untouched)
#   A4lo Integration · concurrent changes to one payment cannot double-book (ADR-0094, audit E1 / money F1 F5 + A7;
#       PaymentsConcurrencyTests, real Postgres + the real migrations, races made deterministic): two dispute events
#       delivered at once book ONE chargeback (the loser 409 Conflicted, not recorded, its redelivery books nothing);
#       the same for two reinstatement events; a status-unchanged reinstatement race is stopped by the unique dispute
#       reference; a second …:chargeback entry is refused by the database (plain references stay non-unique); the
#       DisputeReferenceUnique migration re-references a pre-existing duplicate (#dup-{id}, amounts untouched) instead of
#       failing; a dispute that raced a partial refund books only the remainder; two refunds through the real consumer in
#       the EF consumer outbox are both applied (RefundedMinor = their sum) or the second is refused AmountExceedsRemaining
#       with exactly ONE provider call; the ledger balances
#   A4lq Integration · operator renew is safe (ADR-0096, audit E3 / money F13; SubscriptionRenewEndpointTests, real
#       Payments host + in-process PDP + Postgres + bus outbox): no Idempotency-Key 400; an Ops member (no
#       subscription.manage) 403 permission_denied; a period not ended 409 renewal_not_due; billEarly with the SAME key
#       sent twice at once + a replay → ONE new period and ONE renewal payment (the concurrent one 200 or 409
#       renewal_in_progress); the renew + cancel audit entries reach the timeline; a cancelled subscription 409
#       subscription_cancelled. Also (same ADR): SubscriptionRenewalDunningTests' retry cancels the earlier 3-D Secure
#       intent; RecurringChargeRefundTests' full renewal refund cancels the subscription; DigitalFulfilmentTests'
#       EntitlementsRevoked over the bus cancels only the named line
#   A4lp Integration · usage metering stays right under concurrency (ADR-0095, audit E2 / messaging F5;
#       UsageMeteringConcurrencyTests, real Postgres + the real migrations + the EF bus/consumer outbox, races made
#       deterministic): two records held against each other both count and 25 at once give the exact total; ten first
#       writes for a new customer create ONE balance; one reference recorded twice at once counts once (same balance: the
#       row lock + re-check; another meter: the unique (TenantId, ReferenceId) index → 23505 answered idempotently, the
#       loser's balance unchanged); a blank reference is none; the allowance cap holds for two racing records and a burst
#       of 20 (exactly 10 accepted); a record racing the period close lands wholly before (billed with it) or after (in the
#       new period), and two closes at once bill and roll once; Payments' charge-failed consumer racing a record keeps both
#       changes to the prepaid credit (40001 → retry); the UsageMeteringConcurrency migration re-references a pre-existing
#       duplicate (#dup-{id}) and nulls a blank reference
#   A4lq Integration · admin changes are audited in their own SaveChanges (ADR-0098, audit E5; AdminAuditCoverageTests on the
#       Operations fixture + AdminAuditPricingEntityTests on Phase2): inventory location/stock/restock, order holds, carrier
#       configure/credential/activate (the credential reference never in the entry), usage provision/record, campaigns and
#       content (payload not copied), the billing schedule, the product-type policy, RBAC set-permissions/delete and the MFA
#       policy, a price, supplier-onboarding start and customer links each reach the Audit timeline once under the acting
#       tenant + actor; a refused change (unknown location, over-allowance usage, bad time, unknown permission, negative
#       price, duplicate link) records nothing; Entity also holds the entry in its local hash chain
#   A4ls Integration · old events can't overwrite newer data (ADR-0100, audit E7 / messaging F6; ReadModelVersioningTests,
#       Phase3 with the real broker, consumer outbox and Postgres, each message awaited on the consumer's inbox row): for
#       OfferChanged, ProductUpserted (variants + prices), PromotionChanged, SupplierApprovalChanged (Ordering AND Catalog),
#       SupplierWarehouseChanged, ProductTypeShippingPolicyChanged, StorefrontConfigChanged (Ordering AND Payments' ledger
#       copy) and CurrencyChanged, v2-then-v1 and v1-then-v2 both end on v2; an undated offer message applies to an empty copy
#       and is dropped once a dated one has applied; END TO END a deactivated offer whose earlier activation is delivered
#       again afterwards stays inactive and checkout charges the catalogue price, not the withdrawn offer price; the stock
#       mirror applies only a version not older than held, undated only while unversioned (InventoryAvailabilityProjectionTests);
#       nine racing stock changes publish distinct database-clock versions and the highest carries the final quantity
#       (InventoryServiceTests)
#   A4lt Integration · Catalog's stock mirror cannot drift (ADR-0101, audit E8 / messaging F7; StockMirrorIntegrityTests on
#       Phase4 + CatalogAdminTests): a stock change and its availability event commit in one transaction (a failing publish
#       leaves no stock row or version), the product editor ignores a stale stockQuantity, the republish-availability sweep
#       restores a corrupted mirror, is refused without fulfillment.manage and is audited
#   A4lu Integration · Notifications emails survive restarts and send once (ADR-0102, audit E9 / messaging F9+F10;
#       NotificationsDurabilityTests, real Postgres + the real migrations + the consumer inbox): tracking email still goes to
#       the shopper after the worker restarts (order->email is durable), an order with no known email sends nothing and
#       records a Failed delivery (never the old operations@ placeholder), the same message delivered twice sends one
#       email, retention purges old order->email rows
#   A4lv Integration · unbounded lists page by keyset cursor + the order lists are indexed (ADR-0103, audit E12 /
#       messaging F11+F12; OrderListPagingTests, Phase3, + ProductReviewTests, Phase2, + SellerIdentityEndpointTests,
#       Phase2, + KeysetPagingTests unit): the admin and customer order lists return every order exactly once across
#       pages (rows sharing a CreatedAt included), a cursor replayed by another tenant reads none of the first tenant's
#       rows, a malformed cursor is 400 and an oversized limit is clamped; EXPLAIN shows IX_Orders_UserId_CreatedAt,
#       IX_Orders_TenantId_CreatedAt and the lower(Email) guest-attach index in use; public + admin review lists page
#       while the aggregate rating spans every review; the entity list pages with equal names; the cursor round-trips
#       each key type and the limit clamps
#   A5  Integration · Identity auth: register no-enumeration, logout revocation,
#       /me requires claims, wrong password rejected, reset revokes sessions;
#       master-admin user mgmt (list / reset temp password — revokes sessions, clears lockout, sets must-change /
#       change email) (AdminUserManagementTests); an operator reset ends every session (old token 401), is audited, and
#       the temporary password opens a claim-less session until PUT /password (wrong/unchanged/short refused 400, no
#       session 401), which then ends every other session (AdminPasswordResetSessionTests, ADR-0084);
#       step-up MFA (ADR-0085, MfaStepUpTests): introspection reports the mfa posture (none → enrolled) and a step-up
#       refreshes auth_time; 5 wrong step-up codes lock the account (then even the right code and the password fail); a
#       TOTP code works once for step-up and the login challenge (an earlier step too) and 4 concurrent step-ups with
#       one code let exactly one through; the secret is sealed in the database and the startup pass (MfaSecretSealer)
#       seals a plaintext row that then still verifies; RBAC changes + operator password reset refuse a stale session
#       (claims minted from the real introspection) and succeed after a real step-up; posture "required" → 403
#       mfa_enrollment_required, "none" → allowed, none at all → step_up_required; every Identity sensitive endpoint
#       refuses a stale caller; enrolment/challenge codes are of increasing steps (IdentityMfaTests);
#       step-up on money + secrets (StepUpEnforcementTests): every Payments payment-account / webhook-secret / payout
#       bank-approve route refuses a stale or posture-less caller with step_up_required and admits a fresh one; a
#       payment account is created only after a step-up; a refused refund burns neither its Idempotency-Key nor money;
#       Support's instant refund and RMA approval need it, a return request does not, and the approved refund balances;
#       the 3c_session login cookie takes Secure from the host cookie policy, never the plain-http hop (ADR-0082);
#       role deletion refuses built-in + in-use roles (RoleDeletionTests)
#   A5b Integration · Tenant RLS: transaction-scoped SET LOCAL isolates rows, fails closed,
#       no cross-scope leak, MasterGlobal bypass; Users + Entities FORCE-RLS proven as a
#       non-superuser owner (tenant isolation / platform scope / fail-closed reads AND writes),
#       via the per-request TenantScopeMiddleware (EntityRlsTests, IdentityUsersRlsTests) (ADR-0024)
#   A6  Integration · Catalog: import ≥10k SKUs (the client has the route's 5-minute import budget), a re-import of the
#       unchanged sample touches no product, leaves the outbox empty and every variant at its own SKU's price
#       (ADR-0087, audit E18, CatalogSearchTests), exact search, typo fallback,
#       filters, search + product-detail p95 < 500ms (NFR-5), hostile-input safety;
#       admin catalog editor CRUD — create/edit variants+stock+images+attrs, slug
#       uniqueness, category-required, admin-only (FR-12/BL-2)
#       Catalog go-live readiness projection under concurrency: carrier + payment events for 20
#       new storefronts at once → every row has both flags, no 23505/40001, nothing in _error;
#       redelivery/re-publish idempotent, one signal never clobbers the other; a burst of one
#       signal for one storefront applies in order with no 40001 (serial endpoints); an OLDER event
#       (AsOf) delivered after a newer one never overwrites it, a tie or newer applies
#       (StorefrontReadinessConcurrencyTests); the real Payments/Fulfillment admin paths land readiness in
#       Catalog through their outbox (StorefrontReadinessCrossServiceTests), and 20 payment accounts
#       submitted then activated right after a 30-message outbox burst (parallel delivery, events may arrive
#       inverted) all end ACTIVE in Catalog with no 40001 logged by Payments (ReadinessOutboxOrderingTests);
#       outbox delivery isolation on a real Postgres: REPEATABLE READ meets a changed batch with 40001, READ
#       COMMITTED takes the next one (OutboxDeliveryIsolationIntegrationTests)
#   A6b Integration · Ledger invariant: balanced entry commits, unbalanced rejected,
#       append-only (UPDATE/DELETE blocked)
#   A6c Integration · Money flow: guest checkout saga → confirmed + balanced sale,
#       duplicate webhook = one entry, refund reverses + ledger stays balanced;
#       saga survives an Ordering-host outage mid-payment (NFR-2 chaos/BL-6);
#       admin order cancel guard (confirmed→409 refund-instead, unknown→404);
#       threshold promotions end-to-end (ADR-0051): free shipping above the money threshold,
#       the below-threshold control, product-scoped discount touching only that product's
#       lines, the threshold measured on the OFFER-resolved price (not the catalog price),
#       combinables stacking past a bigger exclusive, and a promotion stacking with the
#       storefront-wide discount with tax on the doubly-discounted base — trial balance 0 in
#       every case (no new ledger line);
#       the promotion x discount x shipping MATRIX with the preview and the charge asserted on the
#       SAME cart (ADR-0054, PromotionMatrixTests): the free-shipping-vs-cash-discount race at a real
#       rate (plus the winner the old 499 guess picked), the provisional path for a shippable cart with
#       no address, an all-digital cart scoring free shipping at 0, two exclusives never summing, an
#       exclusive beating a smaller stack, a tie going to the combinable set, an unmet threshold,
#       free shipping + store-wide discount, free shipping + a product-scoped threshold, coupon +
#       free shipping + store-wide together, a coupon losing the contest without burning its
#       allowance, and a stack capped at the subtotal — each asserting
#       Net - Discount + Ship + Tax = Gross and trial balance 0;
#       Catalog PromotionChanged → Ordering PromotionCopy projection: insert, idempotent
#       re-consume (no duplicate row), deactivation (PromotionProjectionTests);
#       STOREFRONT-SCOPED TAX (ADR-0055, StorefrontTaxScopingTests): two live storefronts sharing ONE
#       currency at 0% exclusive and 25% INCLUSIVE each charge their own rate and their own regime
#       (the old by-currency lookup gave the 0% store the other's 2500 bps and inclusiveness), a
#       low-rate store is not bled into by a louder same-currency neighbour, another TENANT's live
#       store in the same currency is not a tax source, and a storefront that is not live is refused
#       at checkout rather than sold untaxed — money identity + trial balance 0 on every settled path;
#       PER-LINE TAX FACTS (ADR-0063 P1, TaxBreakdownPersistenceTests): an exclusive store with a storefront-wide
#       discount and a ship-rule-exempt line, and an inclusive store with a remainder split, charge their pre-P1
#       totals (10089 / 6054) and persist category/rate/net base/tax/exemption per line + the shipping line +
#       scheme + inclusive on the checkout attempt, Σ line tax + shipping tax == TaxMinor, and the confirmed order
#       carries the same facts verbatim (trial balance 0);
#       CHECKOUT CURRENCY + OFFER GATE (ADR-0059): a EUR cart on an AUD storefront is a 400 naming both
#       currencies, flagged first by /cart/summary (checkoutBlock=CurrencyMismatch, unpriced), nothing
#       booked, and the same store sells once the cart is in AUD (CartCurrencyTests); a subscription
#       bought under the gate still renews in its stored currency and books a balanced renewal entry
#       (SubscriptionRenewalPriceTests); and Catalog's listing/detail and Ordering's checkout AGREE per
#       storefront + currency on offers created through Catalog's real admin API — approved only for
#       another store or only in another currency → hidden AND 400; an unapproved offer elsewhere no
#       longer blocks a listed product → listed AND 201 at catalogue price; approved here → listed AND
#       201 at the offer price; offerless → listed AND 201 (CheckoutOfferGateParityTests);
#       EVERY CART/CHECKOUT REFUSAL IS problem+json (CheckoutProblemDetailsTests + ProblemAssert): empty cart,
#       no real storefront, an unknown coupon (with its
#       couponStatus + couponCode), a catalog price drift (409 carrying the re-priced totals, and the retry
#       then sells), unknown product / variant, a currency the product is not priced in, a missing cart
#       line — each application/problem+json with the old sentence as detail, a title, a traceId and its
#       numeric checkoutBlock / cartRefusal; the gate-specific refusals assert the same shape in their own
#       suites (ship-to, storefront not open, subscription x3, collect, mixed currency, cart currency
#       conflict, coupon per-customer / wrong storefront);
#       ONE OFFER = PRICE + SUPPLY + COST (SupplyOfferSellGateTests + MoneyFlowTests): the owner's example end
#       to end (store A charges 12, ships Y, books 8; store B 10 / X / 6); two stores of one currency
#       with different approved suppliers/costs for one product — an order on store A books store A's
#       supplier + cost to A's accounts, its OrderConfirmed ships via A's fulfilment type (store B's own
#       checkout gets B's), and an RMA restock after the offer is edited reverses exactly the BOOKED cost;
#       the order currency's offer supplies + costs the line, never a better-ranked foreign-currency one
#       (and a foreign-only offer supplies nothing — no relabel, no accrual); a subscription supplied by
#       this store's offer still renews and books in its currency; ledger balanced, every line has Currency;
#       PROMOTION SCOPE + CAPS (PromotionScopeAndCapTests): the per-customer limit under EIGHT
#       concurrent checkouts (the only read-then-write window, held by an advisory lock — proven to
#       fail without it), a storefront-scoped promotion discounting its own store and no other while
#       an all-storefront one reaches every store of its currency, a store-wide discount plus a
#       promotion jointly capped at the subtotal (goods free, never negative, shipping still charged,
#       trial balance 0), and the promotion NAME snapshotted on the order beside its id;
#       PROMOTION ADMIN GUARDS (PromotionAdminGuardTests): a promotion aimed at a storefront of
#       another currency is refused at write time instead of silently never applying, and a coupon can
#       be turned into an automatic promotion in ONE request (drop the code, supply the threshold)
#       while dropping the code with no threshold is still refused;
#       SUBSCRIPTION RENEWAL PRICE (ADR-0057, SubscriptionRenewalPriceTests + CouponTests): a promotion
#       flagged AppliesToRenewals keeps its discount for the life of the subscription while an
#       introductory one discounts the first period only and renewals go back to list, only the flagged
#       half of a STACK rides, the renewal discount never exceeds the discount actually given, and the
#       storefront-wide discount never rides a renewal (first period 1300, renewal 1500); the cart
#       PREVIEW reports the ongoing price too — 1300 today / 2000 from next month on an introductory
#       deal, a permanent promotion's own 1500, and no renewal row at all for a one-time cart;
#       REFUND vs REDEMPTION (ADR-0056, CouponRefundPolicyTests): a confirmed redemption is spent for
#       good — a full refund, a chargeback and a partial refund each leave it Confirmed with the
#       counter untouched and the shopper refused the code a second time, while the release contrast
#       (a checkout that never confirms) stays in CouponRedemptionTests;
#       COUPON ALLOWANCE + PERSISTED ALLOCATION (CouponAllowanceTests): a per-customer hold stranded by
#       a crash is reclaimed instead of locking that shopper out of the coupon forever (while a hold
#       taken minutes ago still refuses the second try), a free-shipping code on an all-digital cart
#       saves nothing so it burns no allowance and the next shopper still gets it, and the per-line
#       discount checkout PERSISTS is read back from the database — a product-scoped promotion lands
#       wholly on its own line and the vector sums to PromotionDiscountMinor exactly;
#       coupon codes end-to-end (ADR-0052, CouponRedemptionTests): the code is REQUIRED for the
#       discount and is actually charged; the cap holds under TEN CONCURRENT checkouts against
#       MaxRedemptions=3 (exactly 3 win, the counter matches the redemption rows); the per-customer
#       limit counts a guest by checkout email across a fresh browser/casing; a failed payment
#       releases the hold so a single-use code is spendable again (and is genuinely blocked while
#       held); redelivered CheckoutCompleted/OrderCancelled neither double-confirm nor double-release;
#       every refusal reports its own reason on /cart/summary and at checkout; and a reservation whose
#       checkout attempt never committed is swept so the cap recovers — trial balance 0;
#       one distributed trace spans the HTTP + MassTransit hops (NFR-7/BL-7);
#       Ordering order-status under concurrency: PaymentDisputed + PaymentChargedBack + two partial refunds
#       for each of 20 orders at once → every order Disputed + PartiallyRefunded, no 40001/23505, nothing in
#       order-status_error; partial-then-full refunds for 10 orders land Refunded AND PartiallyRefunded (queue
#       order kept per order); a redelivered refund is a no-op (endpoint partitioned by order id across all
#       five event types) (OrderStatusConcurrencyTests);
#       ORDER NUMBERS under concurrency (OrderNumberAllocationTests): 24 CheckoutCompleted for ONE brand-new
#       storefront at once → 24 orders, 24 unique numbers ≥ 1000, no 23505/40001 log line, no fault, nothing
#       in order-status_error; NEGATIVE CONTROL: the old read-then-increment under REPEATABLE READ, all racers
#       reading before any writes → 3 of 4 fail with 40001 (row exists) / 23505 (first order); the atomic
#       allocator in the same harness → 8 of 8 succeed, unique and gapless from 1000;
#       ORDER EDITS outside the partition (OrderEditConcurrencyTests): mark-delivered with the current version
#       → 200 (new version returned), repeat → 200 idempotent, body-less → 200; with a STALE version (a
#       dispute landed since) → 409 problem+json orderRefusal 4 + currentVersion, order untouched, retry with
#       currentVersion → 200; a commit between the endpoint's read and its save (row lock held by another
#       transaction) → 409 and the other write survives; PaymentDisputed and mark-delivered fired together
#       for 12 orders → Disputed never lost, Delivered exactly when the endpoint said 200, else 409, no
#       _error growth; guest attach (EmailVerified) concurrent with dispute + partial refund for 6 orders × 3
#       rounds → every order attached AND Disputed AND PartiallyRefunded, no 23505/40001;
#       admin cancel of a paid order → 409 problem+json orderRefusal 2 (MoneyFlowTests)
#   A6d Integration · RMA saga: approve → refund → RefundIssued, double-approve no-op,
#       deny path + require-return → AwaitingReturn → return-received releases the refund;
#       per-line RMA derives the refund server-side from the order snapshot
#       (BL-8);
#       Support order snapshot under concurrency: 3 OrderConfirmed copies (distinct message ids) for
#       each of 20 orders at once → one snapshot per order with its lines, no 23505/40001, nothing in
#       order-snapshot_error (endpoint partitioned by order id); a redelivery / re-publish is a no-op
#       (SupportOrderSnapshotConcurrencyTests); a redelivery carrying UserId FILLS a missing owner and
#       never replaces one or the money (same class);
#       ORDER OWNERSHIP (ADR-0018 amendment 2026-11-27, SupportOrderOwnershipTests): the owner reads the
#       refundable lines (200), opens / reads / replies to a ticket, lists tickets + RMAs by order and
#       requests an RMA (202); another customer gets 404 on every one of them (lines, RMA, open ticket,
#       ticket / RMA by order, ticket by id, reply) and none of the owner's tickets in GET /tickets; an
#       ownerless (guest / not-yet-backfilled) snapshot is 404 to everyone; an unknown order is the same
#       404; anonymous gets 401 (lines was anonymous before); attachments: a stranger can neither upload
#       to nor download from someone else's ticket (404), an operator still downloads (SupportAttachmentTests);
#       DISCOUNTED REFUND BASIS (ADR-0055, RmaRefundBasisTests): a full return of a discounted order
#       is capped at the refundable gross and reaches RefundIssued instead of stranding in
#       RefundPending forever, a partial return refunds the line's DISCOUNTED value (2800, not the
#       4000 it was listed at) and the customer is shown that same number, a line's discount is
#       pro-rated across a partially returned quantity, a pre-ADR-0055 snapshot still refunds but
#       never above the captured gross, a second request can only claim what is left of the gross
#       (nothing left ⇒ 400), and a refund Payments cannot cover ends the RMA in a terminal
#       RefundFailed state instead of going quiet — trial balance 0 throughout;
#       Fulfillment: shipments grouped by source, idempotent;
#       Fulfillment order intake under concurrency: 3 OrderConfirmed copies (distinct message ids) for each
#       of 20 orders at once → exactly one shipment per order+source, and for 10 out-of-stock orders exactly
#       one HeldOrder + one active inventory hold; no 23505/40001, nothing in fulfillment-order-confirmed_error
#       (endpoint partitioned by order id); a redelivery / re-publish is a no-op
#       (FulfillmentShipmentConcurrencyTests)
#       Order-confirmed backfill (ADR-0060): a real confirmed order reloaded by the tool rebuilds exactly the
#       published OrderConfirmed; a Send reaches only queue:fulfillment-order-confirmed with the deterministic
#       backfill message id + header, and no subscriber of the event gets a copy (OrderConfirmedBackfillTests)
#       Storefront-duplicated backfill (ADR-0060): a real duplication through Catalog, read back by the tool's
#       Catalog loader + its audit entry, links to its source by the link Catalog recorded (and, with the link
#       nulled, by inference to the same verdict) and rebuilds exactly the published
#       StorefrontDuplicated; a Send reaches only queue:storefront-duplicated (not fulfillment-storefront-duplicated)
#       with the deterministic backfill id + header, no subscriber gets a copy (StorefrontDuplicatedBackfillTests)
#       Storefront duplicated-from link: the real duplicate endpoint stores the source on the copy (POST response
#       + list read back from the DB), a plain create stores null, an admin PUT carrying the field can't set,
#       repoint or clear it; admin responses only — never the public config (StorefrontDuplicatedFromTests)
#   A6e Unit · Xero journal builder: groups by account, nets to zero, skips empty days
#   A6f Integration · Phase 4 shipping/inventory/fulfilment: reservations + inventory-movement
#       ledger, confirm-on-order stock consumption, carrier quotes (Fake/AusPost/DHL/FedEx/UPS/
#       StarTrack/Pack&Send) + default-parcel fallback + selected checkout shipping amount,
#       revalidation, dropship auto-forward, packages/labels/tracking, manual restock,
#       order holds (auto inventory hold → release → fulfil)
#   A6g Integration · Phase 7 digital supply & billing: a digital line issues an entitlement (no
#       shipment), the non-physical product matrix (download/subscription/usage/manual-service)
#       maps to expected entitlements without shipments, and a mixed order ships physical + entitles
#       digital; a recurring line sets up a
#       subscription that renews (charge via the rail) + cancels; a re-sent request carrying the line quantity
#       re-prices a legacy single-unit subscription in place (750 → 1750, qty 2) and its renewal charges 1750
#       (SubscriptionFlowTests, subscription_quantity_backfill); usage metering rolls records into
#       balances incrementally + idempotently, gates access when overage is off, and bills overage once
#   A6h Unit · Phase 6 compliance/ops primitives (ADR-0029) — run per filter:
#       Audit (hash-chain append/verify/tamper + stream-outbox audit fact staging) · SensitiveAudit (coverage taxonomy + denied attempt) ·
#       ApprovalWorkflow (maker-checker/service-acct/MasterGlobal/expiry) · WebhookDelivery (HMAC sign,
#       anti-SSRF, retry backoff, dispatcher) · ProviderWebhook (inbound verify + replay window) ·
#       Export (CSV RFC4180, signed expiring download, GDPR redaction) · Storage (object-store round-trip,
#       traversal, upload allow-list, image variants) · MfaPolicy (platform-min/tenant-strengthen; step-up → A3zz12) ·
#       Notifications (security-always/marketing-opt-in + minimal alert content) · Region (no region move,
#       retention Retain/Redact/Purge). Plus Payments JobExecutor (scheduled-run success/failure).
#   A6i Integration · seller tax identity (ADR-0063 P2): through the Entity API every scheme's malformed ID is a 400
#       problem+json naming Value/Jurisdiction and a well-formed one is stored normalized with its jurisdiction; the
#       seller lifecycle (409 establishment before designation, 409 second seller, 400 jurisdiction outside the
#       country, 400 duplicate key) and each accepted mutation's local audit entry + AuditEntryRecorded +
#       LegalEntityChanged reach the broker, none for a non-seller (SellerIdentityEndpointTests);
#       entity."SellerEstablishments" FORCE RLS via the REAL migrations as a non-superuser owner — tenant isolation,
#       cross-tenant write rejected, fail-closed reads/writes, platform scope (SellerEstablishmentRlsTests); Catalog
#       admin: invalid TaxJurisdiction/SellerEstablishmentKey → 400 naming the field, values ride
#       StorefrontConfigChanged, an older client's PUT keeps them, "" clears, /duplicate clones them, all audited
#       (StorefrontTaxIdentityAdminTests). Browser: e2e-admin/seller-identity.spec.ts (designate, tax ID refusal +
#       add, establishment, storefront binding; tooltips; capture())
#   A6j Integration · buyer identity at checkout (ADR-0063 P3, BuyerIdentityCheckoutTests): through Ordering's real
#       checkout a guest buys with and without a business block on the same 10 % exclusive store and is charged the
#       SAME net/discount/shipping/tax/gross; the consumer attempt's bill-to is the ship-to, the business one keeps a
#       separate bill-to + the normalized EU VAT ID (DE) and the confirmed order carries both verbatim; a member's
#       ABN order reads back on GET /orders/{id} (taxIdScheme a NUMBER) next to a consumer order with buyer null;
#       five malformed blocks are 400 problem+json checkoutBlock 17 naming the field, nothing booked, cart kept.
#       Browser: e2e/checkout-business-purchase.spec.ts (guest + member, with and without the block; malformed
#       tax ID refused and marked; capture())
#   A6k Browser E2E (Playwright) · preview parity (ADR-0054, e2e/promotion-shipping-parity.spec.ts):
#       a shippable cart with no address shows "free shipping may apply" and never the decided row,
#       and entering an address at checkout quotes the real carrier rate, settles the contest on it,
#       and the cart then renders the decided reward with no hedging; the rate is the cart's server-built quote
#       (POST /cart/shipping-quotes, ADR-0080) and a crafted origin + 1 g parcel in that request changes nothing
#   A7  Storefront deps self-heal (pnpm install --frozen-lockfile when node_modules is absent/npm-installed, like dev-up),
#       then typecheck (tsc) + production build (next build), including
#       auth-aware checkout prefill/review, checkout +/- recalculation, and
#       authenticated confirmation hiding guest account conversion
#   A7c Storefront browser source maps are built (productionBrowserSourceMaps) but the postbuild step moved every
#       .map out of the served <distDir>/static into <distDir>/sourcemaps (audit P1-2; never public)
#   A7d Telemetry scrubber unit spec (e2e/telemetry-scrub.spec.ts, no stack): URLs lose query/fragment and identifier
#       path segments; free text loses emails/JWTs/bearer/secret pairs; a Faro batch keeps no session/user/IP/user
#       agent but keeps trace ids and is never mutated; beforeSend drops Stripe-originated errors; Faro starts only in
#       the top-level non-Stripe window; deployment.environment.name resolution (explicit OTEL_RESOURCE_ATTRIBUTES
#       wins); error reference = digest, else SSR trace id; global-error copy == messages errorPage in all 6 locales
#       + error inbox conversion (ADR-0067): a DSN parses to its store endpoint; Faro exceptions become events with
#       release, environment, trace id, support_ref, Sentry-ordered frames and no session/user/UA/email/query; no
#       exceptions = nothing, a flood is capped; an SSR error becomes a node event with digest, route and trace id
#   A7e Client-IP forwarding unit spec (e2e/client-ip-forwarding.spec.ts "pure", no stack; ADR-0081): the TS signer
#       matches the .NET test vector, X-Forwarded-For resolves to the entry TRUSTED_PROXY_HOPS from the right, entries are
#       normalised (port, brackets, ::ffff:), no key or no address = no headers
#   A7f JSON-LD escaping unit spec (e2e/jsonld-xss.spec.ts "safeJsonLd", no stack; audit F-K): a hostile title stays data
#       (no </script>, no < > & U+2028/2029) and parses back to the same object; the lint rule bans raw JSON.stringify
#       inside dangerouslySetInnerHTML; the live half (hostile product page, window.__xss undefined) runs in browser-e2e
#   A8  No vulnerable NuGet packages
#   A8b No high/critical vulnerabilities in the storefront production deps (pnpm audit --prod --audit-level high, ADR-0070)
#   A9  Backup/restore drill on throwaway Postgres containers (scripts/backup-drill.sh; audit C1, ADR-0086): db-backup.sh a seeded
#       server (real init-databases.sql roles/DBs, a 200-row ledger, RLS FORCE, grants) -> db-restore.sh into an EMPTY server; row counts,
#       trial balance 0, owners, grants, RLS and migration head equal; a corrupted backup is refused; --keep N prunes; the Helm chart's
#       files/db-backup.sh + init-databases.sql copies equal scripts/ + infra/ (skipped, not failed, when docker is unavailable)
#   A9b Release tooling, hermetic (scripts/tests/release-tooling.sh; audit C5, ADR-0058 amendment; also CI build-test): fake gh +
#       throwaway bare origin + fake slow ssh. promote.sh: a skipped heavy gate inherits only from the last commit it RAN on
#       (green), through commits with changes=success; red/neutral/foreign-app/unbounded/no-run → refused; a stalled fetch or
#       push is killed (NET_TIMEOUT) and retried, a push that landed but stalled is detected by re-fetching the stage; a gh 502
#       is retried. pr-merge-on-green.sh: a merge reported failed but MERGED → exit 0. launch.sh --env prod's key set: minted
#       once (mode 600), reused on --reuse, re-minted on --fresh, damaged file refused; rotate-secrets.sh --launch-env keeps the
#       old MFA key as previous, --drop-previous-mfa finishes; the file is git- and docker-ignored
#
# Live full-stack (only with --live; exercises the gateway + storefront paths the
# in-process integration tests do not):
#   L1  Infra healthy: the WHOLE infra set up (all-or-nothing, scripts/lib/infra.sh — every container running +
#       healthy/probed; the core set on CI) + Postgres holds all service DBs from init-databases.sql
#   L2  All six services report /health/ready
#   L2b Release identity (ADR-0064): the catalog service's "Release identity:" startup line carries
#       service.version, deployment.environment.name and vcs.ref.head.revision = the commit this run built
#       (an own boot), or any full SHA on a reused stack (reported against HEAD — it was built earlier)
#   L3  Ping-pong spine flows through the gateway to the Notifications worker
#   L4  Gateway blocks internal health routes (/api/*/health* → 404)
#   L4b Gateway blocks service-to-service routes (/api/{service}/internal/* → 404): Identity's session
#       introspection and the PDP (/internal/authz/decide) never answer from the public origin
#       (gateway_block_internal_paths; source check GatewayConfigTests, unit lane A3)
#   L5  Register → 202, identical body on repeat (no user enumeration)
#   L6  Verification email token delivered; verify-email succeeds
#   L7  Login sets cookie; /me with cookie → 200, without → 401
#   L8  Saved address create → 201
#   L9  Admin RBAC: customer → 403, admin authorized
#   L10 Catalog import → ≥10k accepted, >0 rejected
#   L11 Search: exact (X-Total-Count), typo fallback, category+attribute filter, detail
#   L12 Search latency p95 < 500ms
#   L13 Logout → 204; password reset → login with new password
#   L13s The demo data this run seeded (dev-dummy-data.sh --profile full, incl. seed-monitor-demo.sh's raw-SQL Cancelled
#       order) holds the order identities on EVERY order row: a UUIDv7 id, at least one line, gross = net + shipping
#       (+ tax only when tax-exclusive), lines summing to net and to tax − shipping tax (audit E18, money L-1); skipped
#       on a reused, already-seeded stack (its rows predate this run)
#   L14 Storefront SSR: home/search/product render catalog data; /account redirects
#   L15 Cart: add a product SELLABLE on the demo store (its own listing, in its currency) → cart accepts it
#   L16 Checkout on that store, shipped to a country it serves: order + clientSecret + gross (returns at
#       intent); a refusal prints the HTTP status + its problem+json title/detail/checkoutBlock (raw body
#       if it is not problem+json); the checkout carries an Idempotency-Key (ADR-0074)
#   L16b The same checkout re-sent with the SAME Idempotency-Key through the gateway → 201 with the same order id and
#       `Idempotent-Replayed: true` (re-attached — no second checkout or charge; ADR-0074)
#   L17 Simulate payment → saga confirms the order
#   L17b The confirmed order reached EVERY OrderConfirmed subscriber: a Fulfillment shipment (or hold) AND the
#       Notifications confirmation email (ADR-0060 — a queue shared by two services splits them)
#   L18 Ledger: balanced sale posted, trial balance zero
#   L19 Admin refund → ledger reversal, trial balance stays zero
#   L19b Refund permission live (refund_permission_enforcement): the dev admin's GET /api/identity/me/permissions
#       lists payment.refund (the admin UI enables Refund / Approve from it; L19 refunded through gateway → PEP → PDP)
#   L20 Storefront + Admin E2E in a real browser (Playwright; globalSetup + the order helpers top up the warehouse stock
#       they buy first — e2e-support/stock.ts, ADR-0087): storefront browsing,
#       fixture-manifest catalog scenario products (when seeded), cart + full guest checkout
#       (test payment), a refused checkout showing the service's problem+json detail ("Cart is empty.")
#       in the form instead of a generic failure (e2e/cart-checkout.spec.ts), account flows; admin login, broad operations page rendering
#       (catalog/offers/promotions/orders/commerce ops/payments/payouts/Xero/mission control),
#       RMA action availability, supplier portal readiness/stock/change-request flows,
#       operator RMA approve → refund → RefundIssued + ledger reversal, threshold-promotion
#       authoring through the admin modal (round-tripped via the API, then deactivated),
#       the shopper seeing the promotion row + free shipping in the cart and checkout summary,
#       COUPON authoring through the same modal (code round-tripped in canonical UPPERCASE, the
#       Redemptions column, no threshold required, duplicate code refused) and the shopper applying
#       a code at checkout — invisible until entered, an unknown code showing its OWN reason, the
#       discount row appearing, and remove pricing the cart back at full price (ADR-0052);
#       a cart filled on the EU store and opened on the AU store shows the checkout-blocked notice
#       naming EUR and AUD before checkout (ADR-0059, e2e/currency-tax.spec.ts; needs --data full);
#       on the tax-exclusive US store a product made a monthly subscription (store-scoped offer, deactivated
#       afterwards) previews "Renews monthly at $10.00 + tax" in the cart and at checkout (owner decision
#       2026-10-15, e2e/renewal-plus-tax.spec.ts; needs --data full);
#       the demo customer's monthly subscription put past due (dev renew, LocalMock "3-D Secure required") shows as
#       "Payment due" with a "Complete payment" link on /account; the pay page names the reason and amount, paying
#       makes it active again (owner decision 2026-10-27, e2e/subscription-pay-page.spec.ts; needs --data full);
#       a usage overage for the demo customer charged past due (dev usage charge, LocalMock "3-D Secure required") is
#       listed under "Usage payments due" with a "Complete payment" link on /account; the pay page names the reason,
#       the kind + units and the amount; paying shows ONLY the confirmation (no stale amount due), a second visit reads
#       "Paid" and /account no longer links it (usage_charge_pay_page, e2e/usage-charge-pay-page.spec.ts; needs --data full);
#       a seeded subscription renewed on the LocalMock rail (its period has not ended: 409 renewal_not_due without
#       billEarly, then billEarly=true — ADR-0096) is refunded from the admin Subscriptions renewal history:
#       period 1 reads "Order" (no Refund), the new period "Not refunded"; Refund prefills the full amount, more than
#       the charge is refused in the form, half + a reason → "Confirm refund of …" → "Partially refunded", the rest →
#       "Refunded" with no Refund button, the API agreeing (refundedMinor, payment status 4) — POST /admin/refunds by
#       chargeReference (admin_recurring_charge_refund_action, e2e-admin/subscription-charge-refund.spec.ts; needs
#       --data full); the partial refund leaves the subscription Active, the full one cancels it (D2, ADR-0096);
#       the admin Subscriptions page (e2e-admin/subscriptions.spec.ts) renders its localized table and a row's renewal
#       history, and a Renew of a period that has not ended first asks "Confirm: bill early" — a double click on Renew
#       charges nothing (it lands on "Not now"), the confirm bills exactly one period (ADR-0096);
#       broken-image guards: zero broken images on the storefront (e2e/broken-images.spec.ts) and the
#       admin Catalog (e2e-admin/broken-images.spec.ts), where a thumbnail or image-URL preview whose
#       host is unreachable (request aborted) degrades to the bundled /img/image-placeholder.svg, and a
#       storefront product image whose seed host is unreachable degrades to SafeImage's inline placeholder;
#       every Playwright project is HERMETIC — the shared e2e-support/fixtures.ts answers the external seed-image
#       hosts (picsum.photos, placehold.co; direct or via /_next/image) with a local stand-in, so no spec or
#       networkidle wait depends on a third-party host being up, while a spec's own page.route still wins
#       (e2e/hermetic-images.spec.ts pins the fixture, needs no stack; lint forbids importing `test` from
#       @playwright/test in the e2e dirs);
#       Commerce ops duplicate → Manage on the copy shows "Duplicated from: <source>" whose link opens
#       the source (which shows none), the admin API returning the same read-only id
#       (e2e-admin/commerce-ops-duplicated-from.spec.ts);
#       seller tax identity (ADR-0063 P2): Entities → Details designates the seller of record, refuses a malformed
#       EU VAT ID with its per-scheme reason, stores a valid one as DE123456789, adds/edits the e2e-hq establishment,
#       and Commerce ops binds a storefront to AU + that establishment, every new field carrying a tooltip
#       (e2e-admin/seller-identity.spec.ts);
#       buyer identity at checkout (ADR-0063 P3): a guest fills the Business purchase block (summary unchanged),
#       a malformed EU VAT ID is refused with the localized reason and the input marked aria-invalid, then the
#       fixed ID + a separate billing address place the order, read back via the admin API normalized (DE123456789,
#       scheme 5); a guest without the block is billed to the shipping address; a member orders without and
#       with an ABN block and the account order history shows both bill-tos and one "Australian ABN:
#       51824753556 (AU)" (e2e/checkout-business-purchase.spec.ts; needs --data full);
#       saved business details (ADR-0063 P3b): a member saves them on /account, a malformed EU VAT ID is refused
#       with the localized reason (aria-invalid, input kept), the fixed one shows as "EU VAT number: DE123456789",
#       survives a reload and clears; with details saved, checkout's Business purchase block opens ticked and
#       prefilled, a company-name change places an order that keeps the change while the profile keeps the saved
#       name, and after clearing the next checkout's block is unticked (e2e/account-business-identity.spec.ts;
#       the checkout half needs --data full);
#       a billing address per saved card (mem_2): a member saves two cards and gives the Visa its own billing
#       address on /account (the Mastercard shows none); at checkout the default Visa preselects "Billing address
#       of VISA ending 4242" and fills the bill-to, the Mastercard falls back to the shipping address, and the
#       summary never moves; an edited bill-to with "Save to my account for next time" ticked becomes the order's
#       bill-to and joins the address book while the card keeps its own; the card's address then clears
#       (e2e/saved-card-billing-address.spec.ts; the checkout half needs --data full);
#       storefront observability (audit P1-2/P1-3, e2e/observability-storefront.spec.ts): /probe/error answers 500 with
#       the error page and its digest as the support reference (never the message); /probe/client-error in German
#       shows the localized page with the SSR trace id; Faro initialises and posts to the same-origin /rum with
#       app.name/version/environment; with an email, user id, session id and query strings deliberately offered,
#       the intercepted /rum batches hold none of them (no meta.session/user, no x-faro-session-id) and a same-origin
#       fetch carries traceparent; a Stripe stand-in iframe sends nothing, a framed storefront page starts no Faro,
#       Stripe requests carry no traceparent; the /rum relay answers 202 (fails soft without the faro receiver),
#       413 over the cap, 400 for malformed JSON, 403 cross-site; a production chunk's .map is 404
#       (the framed copy is served without CSP/XFO there — the real storefront refuses to be framed);
#       browser security policy (ADR-0082, audit B3 F-G; e2e/security-headers.spec.ts + e2e-admin/security-headers.spec.ts):
#       storefront pages carry nosniff / Referrer-Policy / X-Frame-Options DENY / Permissions-Policy and a per-response
#       nonce CSP (frame-ancestors 'none', 'strict-dynamic', no 'unsafe-inline' script) whose nonce is on every executable
#       <script>; API routes carry the baseline; HSTS + upgrade-insecure-requests only from a production build reached over
#       https; another origin cannot frame it; home → product → cart → guest checkout (rates, payment step, mock payment)
#       → register → login → account raise NO securitypolicyviolation / CSP console error, and 3c_session (HttpOnly, Lax),
#       3c_storefront and 3c_cart are Secure in the production build; the admin's sign-in page carries the baseline + a
#       no-inline-script CSP with its circuit websocket, and signing in + catalog/orders/ledger/mission-control raise no
#       CSP violation;
#       dev-infra portals (e2e/infra-portals.spec.ts; each skips when its portal is down, i.e. on the core set): RabbitMQ
#       queues after a real checkout, Kafka UI online + a produced message, pgAdmin reveals ordering_db, and GlitchTip
#       (ADR-0067) signs in and lists the ErrorProbeException issue a catalog /health/error-probe 500 just created;
#       observability portals (e2e/observability-portals.spec.ts; skip without the LGTM stack): Grafana + datasources,
#       Loki/Tempo/Mimir ready, every provisioned dashboard's panels return data after a real checkout (RED, SLOs —
#       ADR-0069 — logs, traces), and the Deploys annotation (a new service.version, ADR-0069) is on all five Mimir
#       dashboards, identical, enabled, and marks the running .NET services with their service.version;
#       client-IP forwarding live (ADR-0081, e2e/client-ip-forwarding.spec.ts; skips without .run/gateway.log): a
#       login through the storefront's server action reaches the gateway keyed on the browser's address, source=signed;
#       storefront visibility (ADR-0083, audit B4; e2e/storefront-visibility.spec.ts, own stores taken live through the
#       admin API): a Password store shows only its password page, a wrong password is refused, the right one sets an
#       HttpOnly 3c_sfa_<id> cookie, opens the store and renders it noindex; a Private store and an unknown slug are 404;
#       a Preview store is 404 until the operator's preview link opens it (noindex); the admin's Commerce ops offers a
#       Preview link on a Preview row and shows the /preview/storefront link (e2e-admin/storefront-lifecycle.spec.ts);
#       step-up MFA in the admin (ADR-0085, e2e-admin/step-up.spec.ts; skips when /api/identity/dev/admins is not
#       mapped, i.e. outside Development): a throwaway admin signs in with its password, is enrolled in TOTP from a
#       second session, and creating a role then opens the "Confirm it's you" dialog (focus on the code field); a wrong
#       code is refused with a message, the right one creates the role, and deleting it right after asks nothing more;
#       webhook secrets in the admin (ADR-0092, e2e-admin/webhook-secrets.spec.ts): the seed admin (platform staff) sees
#       the section on Security, registers a secret (masked, "platform"), and deactivating asks for a confirm first
#       (Cancel keeps it active; Confirm deactivate retires it)
#   L20b Telemetry reaches the LGTM stack (observability audit P0-3/P1-1/P1-4): after the live journeys, Loki holds
#       gateway logs (OTLP logs pipeline, service_name=gateway) and Tempo holds Npgsql DB spans
#       (span.db.system.name=postgresql) and Admin traces (resource.service.name=admin, from L20's admin flows);
#       Loki holds "Security:" lines under log_category=security (ADR-0065 Q2), Mimir the MassTransit consume counter
#       and the System.Runtime GC counter.
#       Skipped, not failed, when Loki/Tempo are not running (the core infra set in PR CI has no LGTM)
#   L20c Error inbox (GlitchTip, ADR-0067; owner decision Q5): catalog's internal /health/error-probe answers 500
#       problem+json with a W3C traceId, and GlitchTip's backend project gets an issue tagged with that trace_id whose
#       latest event carries catalog's release (its "Release identity:" service.version); the storefront project has a
#       runtime:node issue (L20's /probe/error via onRequestError) seen during this run with a trace id and a release;
#       a Faro-shaped exception batch posted same-origin to /rum (L20's spec intercepts /rum in the page) becomes a
#       storefront issue with its trace id and the storefront's release. Skipped when GlitchTip is not running (core set)
#   L20d Continuous profiling (Pyroscope, ADR-0068): a CPU profile pushed to /ingest under a unique service name is
#       found again through the query API (label values + its frames in the merged flamegraph) — true on every
#       platform; .NET service profiles are reported when present and SKIPPED (with the reason) on bare-run, where the
#       Linux-only .NET profiler is not loaded; Grafana has the Pyroscope datasource and Tempo's tracesToProfiles link.
#       Skipped without Pyroscope
#   L20e Alert rules (ADR-0065/0089, audit C3; scripts/check-alert-rules.sh): Grafana provisioned exactly the rules of
#       rules.yml, none is in evaluation error, every rule's query runs against Mimir/Loki, and the SOURCE rules (service
#       readiness, Postgres up + connections, RabbitMQ up + alarms, disk, outbox backlog, checkout sweep gauges, ledger
#       trial balance) return a series — no rule is silently inert. Skipped without Grafana (core infra set)
#   BEGIN GENERATED TEST INVENTORY (scripts/check-test-hygiene.sh --write — never edit by hand)
#   src/Admin/tests — A3 unit lane:
#       AdminIpAllowlistTests AdminPermissionsTests AdminSessionTests ResxCompletenessTests StepUpGatewayClientTests
#   src/Cli/tests — A3 unit lane:
#       CliTests
#   src/Gateway/tests — A3 unit lane:
#       ClientIpSignatureTests GatewayAuthRateLimitTests RateLimitPolicyTests SecurityHeadersTests StepUpClaimsTests
#       TrustedForwardedHeadersTests
#   src/Services/Audit/tests — A3 unit lane:
#       AuditProjectionTests
#   src/Services/Catalog/tests — A3 unit lane:
#       OfferTests ProductModelTests ProductShipRuleTests ProductTypeShippingPolicyTests PromotionTests
#       PublicationTests SampleDataImporterTests StorefrontCostAssumptionsTests StorefrontDiscountTests
#       StorefrontDuplicateTests StorefrontLifecycleTests StorefrontReadinessModelTests StorefrontTaxIdentityTests
#       StorefrontThemeTests StorefrontVisibilityTests
#   src/Services/Entitlement/tests — A3 unit lane:
#       EntitlementRevocationTests EntitlementTests
#   src/Services/Entity/tests — A3 unit lane:
#       ApprovalWorkflowTests AuditEmitterTests AuditStoredPrecisionTests AuditTests CurrencyTests
#       CustomerEntityLinkTests DuplicateDetectionTests EntityDetailsTests EntityRecordTests ExportTests
#       LegalEntityChangedTests MoneyFormatTests NotificationsTests ProviderWebhookTests RegionTests
#       SellerEstablishmentTests StorageTests SupplierChangeRequestTests SupplierOnboardingTests
#       SupplierSelfServiceTests TaxIdentifierFormatTests WebhookDeliveryTests
#   src/Services/Fulfillment/tests — A3 unit lane:
#       CarrierAdapterTests CarrierIntegrationTests DropshipTests FulfillmentConsumerTests InventoryReservationTests
#       InventoryTests PackageTests ParcelPackingTests ParcelResolverTests ShipmentGroupingTests
#   src/Services/Identity/tests — A3 unit lane:
#       Argon2idPasswordHasherTests BusinessIdentityTests CustomerProfileTests DevSecretGuardTests MfaPolicyTests
#       OpaqueTokenTests PolicyDecisionServiceTests PolicyEngineTests RbacAndTenancyTests RbacManagementServiceTests
#       SupplierClaimAuthTests TotpSecretProtectorTests TotpTests ValkeyBrownoutTests
#   src/Services/Marketing/tests — A3 unit lane:
#       AnalyticsCollectorTests AttributionTests CampaignTests ProductFeedTests ShortLinkTests StorefrontPublishTests
#   src/Services/Ordering/tests — A3 unit lane:
#       BuyerIdentityTests CheckoutGateTests CheckoutIdempotencyTests CheckoutStateMachineTests CheckoutTests
#       CouponTests EuDistanceRenewalConsumerTests EuOssTaxStrategyTests EuVatSpecialTerritoriesTests
#       ManualServicePlaceOfSupplyTests OfferResolutionTests OrderAuditTests OrderConfirmedInvoicingFactsTests
#       OrderLineDiscountsTests OrderRaceGuardTests OrderStoredTimeTests OrderingProblemsTests
#       OssSubscriptionTermsTests OssTaxSharesTests PerLineTaxDestinationTests PricingTests ProductCopyPriceTests
#       ProductSellabilityTests PromotionEvaluatorTests PromotionPreviewTests RenewalDistanceSaleTests
#       ShipmentPlanTests ShippingChargeTests StorefrontVisibilityProjectionTests SubscriptionRenewalQuantityTests
#       TaxBreakdownTests VariantCartTests
#   src/Services/Payments/tests — A3 unit lane:
#       CardBillingAddressTests ChargebackLedgerTests CheckoutReattachAuthorizeTests CheckoutSettlementTenantTests
#       DirectDebitMandateTests EarlyWebhookTests IdempotencyGuardTests JobExecutorTests LedgerAttributionTests
#       MockEmailPaymentProviderTests NoSharedAccountPostingTests OrderCostLedgerTests OrphanPaymentRefundTests
#       OssRenewalTaxTests OssRenewalThresholdTests OssTaxAccountTests PayloadRedactorTests PaymentAccountTests
#       PaymentCustomerEmailRecordTests PaymentModeGuardTests PaymentModeResolverTests PaymentProblemMappingTests
#       PaymentProviderRegistryTests PaymentSecretResolverTests ProcessingFeeTests ProviderAdapterTests
#       ProviderCancelTests ProviderRegistrationTests RecurringChargeAmountTests RecurringChargePaymentTests
#       RecurringChargeTaxTests RefundPostingConsumerTests RefundProviderResolverTests RefundRefusalTests
#       RefundReversalSplitTests ReturnedGoodsValuedConsumerTests SandboxCaptureProviderTests SavedCardOwnershipTests
#       SavedCardTests SettledChargeEventTests StorefrontAccountCodeTests StorefrontBillingScheduleTests
#       StorefrontLedgerRoutingTests StripeDisputeWebhookTests StripeRequestShapeTests StripeWebhookSecretTests
#       SubscriptionDunningTests SubscriptionRenewSafetyTests SubscriptionRenewalOutcomeTests
#       SubscriptionStoredTimeTests SubscriptionTests SupplierPayableTests UsageAutoLoadSavedCardTests
#       UsageChargeDunningTests UsageChargePayTests WebhookSignatureBindingTests XeroJournalBuilderTests
#       XeroMappingTests
#   src/Services/Pricing/tests — A3 unit lane:
#       PriceTests
#   src/Services/Support/tests — A3 unit lane:
#       RmaRefundAttributionTests RmaRefundTaxTests
#   src/Services/Usage/tests — A3 unit lane:
#       UsageAutoLoadSavedCardTests UsageChargeFeedbackTests UsageTests
#   src/Services/Workflow/tests — A3 unit lane:
#       WorkflowProjectionConsumerTests WorkflowRunTests
#   src/SupplierPortal/tests — A3 unit lane:
#       SupplierResxCompletenessTests SupplierSessionTests
#   src/Workers/Notifications/tests — A3 unit lane:
#       AccountAndSupportEmailConsumerTests
#   tests/3commerce.IntegrationTests — A3 unit lane + A4–A6 integration (Category=Integration):
#       AdminAuditCoverageTests AdminAuditPricingEntityTests AdminMutationAuditGuardTests
#       AdminPasswordResetSessionTests AdminTenantScopingTests AdminTicketTests AdminUserManagementTests
#       AdminUserTenantGateTests ApprovalGatedAvailabilityTests AuditChainPostgresTests AuditTimelineProjectionTests
#       BlazorTelemetryTests BusStartupTests BuyerIdentityCheckoutTests BuyerTaxIdFormatParityTests
#       CarrierServiceTests CartCurrencyTests CatalogAdminTests CatalogOfferDuplicateGuardTests
#       CatalogOfferPublishTests CatalogSearchTests CatalogStorefrontAdminTests CatalogVisibilityTests
#       CheckoutExpirySweepTests CheckoutIdempotencyTests CheckoutOfferGateParityTests CheckoutProblemDetailsTests
#       CheckoutSettlementTenantRlsTests ConfirmOnOrderTests ConnectionPoolBudgetTests ConsumerEndpointNameTests
#       ConsumerTestCoverageGuardTests ContractTests CouponAllowanceTests CouponRedemptionTests
#       CouponRefundPolicyTests CurrencyCatalogTests DigitalFulfilmentTests DigitalMeTests DropshipRedeliveryTests
#       DropshipServiceTests EarlyWebhookRaceTests EmailKeyedMeSurfaceTests EntityRlsTests ErrorTrackingTests
#       EuOssCheckoutTests EuStandardVatRateParityTests EventuallyTests FulfillmentFlowTests
#       FulfillmentShipmentConcurrencyTests GatewayConfigTests GuestConversionTests IdentityAddressesRlsTests
#       IdentityAuthTests IdentityBusinessIdentityRlsTests IdentityMfaTests IdentityUsersRlsTests
#       InventoryAvailabilityProjectionTests InventoryServiceTests InvoicingContractFactsTests JobControlServiceTests
#       JobRunLockTests KeysetPagingTests LedgerEntryFilterTests LedgerInvariantTests MandateFlowTests
#       MarketingAnalyticsTests MarketingPublishingTests MfaStepUpTests MockEmailCaptureTests MoneyFlowTests
#       NotificationEmailSafetyTests NotificationsDurabilityTests OpsAlertMetricsTests OrderConfirmedBackfillTests
#       OrderConfirmedOwnerContractTests OrderEditConcurrencyTests OrderHoldTests OrderListPagingTests
#       OrderNumberAllocationTests OrderStatusConcurrencyTests OrderingAdminTenantScopingTests OutboxDeliveryTests
#       PaymentAccountAdminTests PaymentCustomerEmailBackfillRlsTests PaymentCustomersRlsTests
#       PaymentTenantBackfillTests PaymentsConcurrencyTests PaymentsTenantBindingTests PermissionGateTests
#       ProductReviewTests ProductSellabilityCheckoutTests ProductShipRuleTests ProductTypePolicyTests
#       ProfileBusinessIdentityEndpointTests ProfilingTests ProjectionVersionTests PromotionAdminGuardTests
#       PromotionMatrixTests PromotionProjectionTests PromotionScopeAndCapTests ReadModelVersioningTests
#       ReadinessOutboxOrderingTests RecurringChargeRefundTests RecurringCheckoutGateTests RedisConnectionTests
#       RedisDedupeStoreTests RedisRateLimitStoreTests RedisSessionCacheTests RedisTracingTests RefundAttributionTests
#       RefundIdempotencyTests RefundPermissionTests ReleaseIdentityTests RenewalUsageTaxTests ReservationServiceTests
#       RestockTests RlsIsolationTests RmaCustomerViewTests RmaRefundBasisTests RmaSagaTests RoleDeletionTests
#       SavedCardBillingAddressTests SavedPaymentMethodsRlsTests SecurityLogIntegrationTests SecurityLogTests
#       SellerEstablishmentRlsTests SellerIdentityEndpointTests ServiceTelemetryInstrumentationTests
#       SessionCacheAuthFlowTests SettledChargeContractTests ShipmentPackageTests ShippingQuoteCheckoutTests
#       ShippingQuoteEndpointTests ShippingQuoteServiceTests ShippingRevalidationTests SpineTests
#       StepUpEnforcementTests StepUpGateTests StockMirrorIntegrityTests StockReservationTests
#       StorefrontConfigBackCompatTests StorefrontDuplicatedBackfillTests StorefrontDuplicatedFromTests
#       StorefrontGoLiveReadinessTests StorefrontProductListingTests StorefrontReadinessConcurrencyTests
#       StorefrontReadinessCrossServiceTests StorefrontTaxIdentityAdminTests StorefrontTaxProjectionTests
#       StorefrontTaxScopingTests StorefrontTrustTests StorefrontVisibilityCatalogTests
#       StorefrontVisibilityCheckoutTests StreamKafkaTraceIntegrationTests StreamLaneHardeningTests
#       StreamTracePropagationTests SubscriptionAutoRenewTests SubscriptionFlowTests SubscriptionRenewEndpointTests
#       SubscriptionRenewalActionEmailTests SubscriptionRenewalDunningTests SubscriptionRenewalPriceTests
#       SupplierLoginProvisioningTests SupplierPayoutAdminTests SupplyOfferSellGateTests SupportAttachmentTests
#       SupportOrderOwnershipTests SupportOrderSnapshotConcurrencyTests TaxBreakdownPersistenceTests TestHygieneTests
#       UsageAutoLoadSavedCardIntegrationTests UsageAutoLoadSkippedContractTests UsageAutoLoadTests
#       UsageChargeFeedbackIntegrationTests UsageChargePayPageIntegrationTests UsageChargeRevenueTests
#       UsageMeteringConcurrencyTests UsageMeteringTests UsagePeriodCloseTests WarehouseCollectAndDeliverTests
#       WebhookRegistrationSyncTests WebhookSecretAccountBindingMigrationTests WebhookSecretAdminTests
#       XeroMappingAdminTests
#   tools/order-confirmed-backfill/tests — A3 unit lane:
#       BackfillOptionsAndQueuesTests BackfillPlannerTests BackfillRunnerTests EmailEvidenceMatcherTests
#       OrderConfirmedMappingTests PaymentCustomerEmailBackfillTests StorefrontBackfillOptionsAndQueuesTests
#       StorefrontBackfillPlannerTests SubscriptionQuantityBackfillTests SupportOrderOwnerBackfillTests
#   src/Storefront/e2e — L20 Playwright (project storefront):
#       account-business-identity.spec.ts approval-scope-guard.spec.ts auth.spec.ts broken-images.spec.ts
#       browse.spec.ts cart-checkout.spec.ts catalog-product-types.spec.ts checkout-business-purchase.spec.ts
#       checkout-collect-warehouse.spec.ts client-ip-forwarding.spec.ts currency-tax.spec.ts hermetic-images.spec.ts
#       home-render.spec.ts i18n-switcher.spec.ts infra-portals.spec.ts jsonld-xss.spec.ts
#       observability-portals.spec.ts observability-storefront.spec.ts promotion-shipping-parity.spec.ts
#       renewal-plus-tax.spec.ts saved-card-billing-address.spec.ts screenshots.spec.ts security-headers.spec.ts
#       ship-rules.spec.ts ship-to.spec.ts storefront-coupons.spec.ts storefront-discount.spec.ts
#       storefront-promotions.spec.ts storefront-ux-seo-a11y.spec.ts storefront-visibility.spec.ts
#       subscription-pay-page.spec.ts telemetry-scrub.spec.ts usage-charge-pay-page.spec.ts
#   src/Storefront/e2e-admin — L20 Playwright (project admin):
#       admin-actions.spec.ts admin.spec.ts approval-gated-availability.spec.ts broken-images.spec.ts
#       catalog-variant-spacing.spec.ts commerce-ops-discount.spec.ts commerce-ops-duplicated-from.spec.ts
#       commerce-ops-publication.spec.ts currencies.spec.ts currency-coverage.spec.ts
#       currency-variable-decimals.spec.ts dashboard-cash-breakdown.spec.ts destructive-confirm.spec.ts
#       financials-chart.spec.ts financials.spec.ts i18n-locales.spec.ts ledger-filters.spec.ts
#       ledger-storefront-column.spec.ts mission-control-run-now.spec.ts mission-control.spec.ts
#       offer-form-dropdowns.spec.ts offer-storefront-pricing.spec.ts offers-product-search.spec.ts
#       offers-storefront-window.spec.ts offers-title-modal.spec.ts operations.spec.ts
#       orders-storefront-filters.spec.ts promotions-admin.spec.ts screenshots.spec.ts security-headers.spec.ts
#       seller-identity.spec.ts step-up.spec.ts storefront-lifecycle.spec.ts subscription-charge-refund.spec.ts
#       subscriptions.spec.ts supplier-console.spec.ts suppliers.spec.ts webhook-secrets.spec.ts xero-target.spec.ts
#   src/Storefront/e2e-supplier — L20 Playwright (project supplier):
#       supplier-details.spec.ts supplier-i18n-locales.spec.ts supplier-identifiers.spec.ts
#       supplier-orders-deliver.spec.ts supplier-warehouse.spec.ts supplier.spec.ts
#   END GENERATED TEST INVENTORY
# ─────────────────────────────────────────────────────────────────────────────

set -uo pipefail
cd "$(dirname "$0")/.."
ROOT="$(pwd)"

# Keep a Mac awake for the whole run. A run that outlasts the display going off is put to sleep at the end of a
# dark-wake window: Docker, the broker and the test process pause, and a test waiting on wall-clock time fails on
# wake (engineering-gotchas.md, "host sleep"). caffeinate -i blocks idle sleep, -s system sleep on AC power; it
# exits with the run. No-op where caffeinate does not exist (Linux, CI).
if [[ "$(uname -s)" == Darwin && -z "${E2E_VERIFY_CAFFEINATED:-}" ]] && command -v caffeinate >/dev/null 2>&1; then
  export E2E_VERIFY_CAFFEINATED=1
  exec caffeinate -is "$ROOT/scripts/e2e-verify.sh" "$@"
fi

export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export PATH="$DOTNET_ROOT:$DOTNET_ROOT/tools:$PATH"

GATEWAY="http://localhost:8080"
STOREFRONT="http://localhost:3000"
MODE="auto"
[[ "${1:-}" == "--live" ]] && MODE="auto+live"
[[ "${1:-}" == "--live-only" ]] && MODE="live"

[[ "${CI:-}" == true ]] && export INFRA_SET="${INFRA_SET:-core}"
source "$ROOT/scripts/lib/infra.sh"
source "$ROOT/scripts/lib/release.sh"   # release_revision (ADR-0064): what an own boot stamps + L2b expects
source "$ROOT/scripts/lib/procs.sh"
source "$ROOT/scripts/lib/preflight.sh"  # require_storefront_deps: A7 self-heals a missing/npm-installed node_modules (ADR-0070)
source "$ROOT/scripts/lib/glitchtip.sh"  # the dev error inbox (ADR-0067): SENTRY_DSN for the frontends, L20c queries
source "$ROOT/scripts/lib/client-ip.sh"  # the storefront's client-IP signing key (ADR-0081)

PASS=0 FAIL=0
declare -a FAILED=()

pass() { printf '  \033[32m✓\033[0m %s\n' "$1"; PASS=$((PASS+1)); }
fail() { printf '  \033[31m✗ %s\033[0m\n' "$1"; FAIL=$((FAIL+1)); FAILED+=("$1"); }
stage() { printf '\n\033[1m== %s ==\033[0m\n' "$1"; }
skip() { printf '  \033[33m- %s (skipped)\033[0m\n' "$1"; }
# check "<label>" <expected_substring> <command...>  — passes if command output contains substring
check() {
  local label="$1" want="$2"; shift 2
  local out; out="$("$@" 2>&1)"
  if [[ "$out" == *"$want"* ]]; then pass "$label"; else fail "$label (wanted '$want')"; fi
}

# problem_summary <file>: one line for an error body — "title — detail [checkoutBlock=N …]" when it is RFC 9457
# problem+json (every Ordering cart/checkout refusal is), else its first 400 bytes verbatim.
problem_summary() {
  python3 - "$1" <<'PY' 2>/dev/null || head -c 400 "$1" 2>/dev/null
import json, sys
raw = open(sys.argv[1], encoding="utf-8", errors="replace").read()
try:
    p = json.loads(raw)
    assert isinstance(p, dict) and ("title" in p or "detail" in p)
except Exception:
    print(raw[:400]); sys.exit(0)
codes = " ".join(f"{k}={p[k]}" for k in ("checkoutBlock", "cartRefusal", "orderRefusal", "couponStatus", "errorCode") if k in p)
print(f"{p.get('title', '')} — {p.get('detail', '')}" + (f" [{codes}]" if codes else ""))
PY
}

# ── Automated suites ─────────────────────────────────────────────────────────
run_automated() {
  stage "A1–A2  Build + format"
  if dotnet build "$ROOT/3commerce.sln" 2>&1 | grep -q '0 Warning(s)'; then pass "A1 build, 0 warnings"; else fail "A1 build/warnings"; fi
  if dotnet format "$ROOT/3commerce.sln" --verify-no-changes >/dev/null 2>&1; then pass "A2 format clean"; else fail "A2 format"; fi

  stage "A3  Backend unit + contract tests"
  if dotnet test "$ROOT/3commerce.sln" --no-build --filter 'Category!=Integration' 2>&1 | grep -q 'Failed: *0'; then pass "A3 unit/contract"; else fail "A3 unit/contract"; fi

  stage "A3b Promotions + coupons (ADR-0051/0052/0054) — Catalog domain, shared evaluator, preview basis, engine, coupon gate"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~PromotionTests|FullyQualifiedName~PromotionEvaluatorTests|FullyQualifiedName~PromotionPreviewTests|FullyQualifiedName~PricingTests|FullyQualifiedName~CouponTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3b promotions + coupons"; else fail "A3b promotions + coupons"; fi

  stage "A3c Checkout gates (ADR-0059) — storefront currency + per-storefront/currency supply availability + supply offer + refusal codes"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~CheckoutGateTests|FullyQualifiedName~OfferResolutionTests|FullyQualifiedName~CheckoutTests|FullyQualifiedName~OrderingProblemsTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3c checkout gates + supply offer + refusal codes"; else fail "A3c checkout gates + supply offer + refusal codes"; fi

  stage "A3d One receive endpoint per service (ADR-0060) — no queue shared across services"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~ConsumerEndpointNameTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3d unique receive endpoints"; else fail "A3d unique receive endpoints"; fi

  stage "A3e Order-confirmed + storefront-duplicated backfill tool (ADR-0060) — evidence, selection, re-run safety"
  if dotnet test "$ROOT/tools/order-confirmed-backfill/tests" --no-build 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3e order-confirmed backfill"; else fail "A3e order-confirmed backfill"; fi

  stage "A3f Services wait for their bus — bounded WaitUntilStarted, unreachable broker fails the start"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~BusStartupTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3f services wait for their bus"; else fail "A3f services wait for their bus"; fi

  stage "A3fv Valkey brownout — a timeout is an outage, not a 500 (audit F13)"
  if dotnet test "$ROOT/src/Services/Identity/tests" --no-build --filter 'FullyQualifiedName~ValkeyBrownoutTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3fv valkey brownout"; else fail "A3fv valkey brownout"; fi

  stage "A3g Order-write race guards — order-number allocator pool, xmin token, guest attach on the order partition"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OrderRaceGuardTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3g order-write race guards"; else fail "A3g order-write race guards"; fi

  stage "A3h Renewal + usage tax (ADR-0063 P4) — inclusive split, exclusive add-on, 0%/exempt/unknown, ledger shape"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~RecurringChargeTaxTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3h renewal + usage tax"; else fail "A3h renewal + usage tax"; fi

  stage "A3i Projection waits + outbox delivery — awake-time budget + final poll; READ COMMITTED delivery"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~EventuallyTests|FullyQualifiedName~OutboxDeliveryTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3i projection waits + outbox delivery"; else fail "A3i projection waits + outbox delivery"; fi

  stage "A3j No secrets in email logs (audit P0-2) — full body in Development only, boot guard elsewhere"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~NotificationEmailSafetyTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3j no secrets in email logs"; else fail "A3j no secrets in email logs"; fi

  stage "A3k Release stamping (ADR-0064) — service.version + vcs.ref.head.revision + deployment.environment.name"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~ReleaseIdentityTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3k release stamping"; else fail "A3k release stamping"; fi

  stage "A3l Exclusive-tax renewal + usage charges — price + tax charged, pinned per key, per-renewal commit"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~RecurringChargeAmountTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3l exclusive-tax renewal + usage charges"; else fail "A3l exclusive-tax renewal + usage charges"; fi

  stage "A3m Per-line tax breakdown (ADR-0063 P1) — strategy == old inline checkout, lines sum to the total, exponents 0/2/3"
  if dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~TaxBreakdownTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3m per-line tax breakdown"; else fail "A3m per-line tax breakdown"; fi

  stage "A3n Unsettled renewals dun + renewal price × quantity (owner decisions 2026-10-27) — PastDue, no advance, no posting, 3DS email"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~SubscriptionRenewalOutcomeTests' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~SubscriptionRenewalQuantityTests' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~SubscriptionRenewalActionEmailTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3n unsettled renewals dun + renewal price × quantity"; else fail "A3n unsettled renewals dun + renewal price × quantity"; fi

  stage "A3o Stored-precision subscription times — microsecond truncation, renewal key stable across a reload"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~SubscriptionStoredTimeTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3o stored-precision subscription times"; else fail "A3o stored-precision subscription times"; fi

  stage "A3p Dunning retries + complete-payment page (owner decisions 2026-10-27) — days 1/3/7, fresh keys, one amount, cancel"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~SubscriptionDunningTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3p dunning retries + complete-payment page"; else fail "A3p dunning retries + complete-payment page"; fi

  stage "A3q Seller tax identity (ADR-0063 P2) — tax-ID schemes, establishments, LegalEntityChanged, storefront binding, back-compat"
  if dotnet test "$ROOT/src/Services/Entity/tests" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~TaxIdentifierFormatTests|FullyQualifiedName~SellerEstablishmentTests|FullyQualifiedName~LegalEntityChangedTests)' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Catalog/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~StorefrontTaxIdentityTests' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~StorefrontConfigBackCompatTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3q seller tax identity"; else fail "A3q seller tax identity"; fi

  stage "A3r EU OSS tax strategy (ADR-0063 P1b) — EU-27 rates, EUR 10,000 threshold, effective dates, inclusive shelf price, non-EU byte-identical"
  if dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~EuOssTaxStrategyTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3r EU OSS tax strategy"; else fail "A3r EU OSS tax strategy"; fi

  stage "A3s Buyer identity at checkout (ADR-0063 P3) — bill-to default, business block, per-scheme format parity (Entity, Ordering, Identity)"
  if dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~BuyerIdentityTests|FullyQualifiedName~OrderingProblemsTests)' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~BuyerTaxIdFormatParityTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3s buyer identity at checkout"; else fail "A3s buyer identity at checkout"; fi

  stage "A3t Renewal + usage charges are payments (renewal_usage_refund_path) — refund by reference, own tax nets to 0, disputes"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~RecurringChargePaymentTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3t renewal + usage charge payments"; else fail "A3t renewal + usage charge payments"; fi

  stage "A3u Settled-charge events + usage charge failure feedback (ADR-0063 P4b) — once per settled charge, dunning, reversal"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~SettledChargeEventTests|FullyQualifiedName~UsageChargeDunningTests)' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Usage/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~UsageChargeFeedbackTests' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~SettledChargeContractTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3u settled-charge events + usage charge feedback"; else fail "A3u settled-charge events + usage charge feedback"; fi

  stage "A3v Invoicing contract facts (ADR-0063 P5) — OrderConfirmed facts, pre-P5 back-compat, RMA refund line attribution"
  if dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OrderConfirmedInvoicingFactsTests' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Support/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~RmaRefundAttributionTests' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~InvoicingContractFactsTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3v invoicing contract facts"; else fail "A3v invoicing contract facts"; fi

  stage "A3w Stored-precision order times — microsecond truncation, published CapturedAt == the backfill's rebuild"
  if dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OrderStoredTimeTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3w stored-precision order times"; else fail "A3w stored-precision order times"; fi

  stage "A3x Audit hash at stored precision (ADR-0029 amendment) — µs before hashing, legacy rows re-verified, tamper still caught"
  if dotnet test "$ROOT/src/Services/Entity/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~AuditStoredPrecisionTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3x audit hash at stored precision"; else fail "A3x audit hash at stored precision"; fi

  stage "A3y Refunds need payment.refund (ADR-0025 amendment) — PEP 403 + Denied audit, fail-closed 503, role defaults"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~PermissionGateTests' 2>&1 \
      | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Identity/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~PolicyDecisionServiceTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3y refunds need payment.refund"; else fail "A3y refunds need payment.refund"; fi

  stage "A3z Saved default business identity (ADR-0063 P3b) — checkout's per-scheme rules, refusals name the field, bounds"
  if dotnet test "$ROOT/src/Services/Identity/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~BusinessIdentityTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3z saved default business identity"; else fail "A3z saved default business identity"; fi

  stage "A3zd Per-line tax destination (ADR-0063 § 16) — goods at the ship-to, e-services at the bill-to, threshold per sale"
  if dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~PerLineTaxDestinationTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zd per-line tax destination"; else fail "A3zd per-line tax destination"; fi

  stage "A3zt EU special VAT territories + Northern Ireland (ADR-0063 § 16) — Art. 6 exports zero-rated, XI goods OSS, Monaco = FR"
  if dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~EuVatSpecialTerritoriesTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zt EU special VAT territories"; else fail "A3zt EU special VAT territories"; fi

  stage "A3ze Saved card billing address (mem_2) — normalized, refusals name the part, stored-precision UpdatedAt, charge snapshot unchanged"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~CardBillingAddressTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3ze saved card billing address"; else fail "A3ze saved card billing address"; fi
  stage "A3zu Auto top-ups charge the default saved card (jobmgr_3_settlement) — skipped without one, paused, resumed"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~UsageAutoLoadSavedCardTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Usage/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~UsageAutoLoadSavedCardTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~UsageAutoLoadSkippedContractTests|FullyQualifiedName~ConsumerEndpointNameTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zu auto top-ups charge the default saved card"; else fail "A3zu auto top-ups charge the default saved card"; fi

  stage "A3zv Usage complete-payment page (usage_charge_pay_page) — on-session, fresh key, pinned amount, settled once"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~UsageChargePayTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~SettledChargeContractTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zv usage complete-payment page"; else fail "A3zv usage complete-payment page"; fi
  stage "A3zw OSS renewals (ADR-0063 § 16) — the destination's rate on the charge's local date, pinned, rate-table parity"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OssRenewalTaxTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OssSubscriptionTermsTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~EuStandardVatRateParityTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zw OSS renewals"; else fail "A3zw OSS renewals"; fi
  stage "A3zx OSS threshold crossing (ADR-0063 § 16) — a Domestic cross-border renewal re-decided against the seller's turnover"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OssRenewalThresholdTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~RenewalDistanceSaleTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~EuStandardVatRateParityTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zx OSS threshold crossing"; else fail "A3zx OSS threshold crossing"; fi
  stage "A3zy Per-destination OSS tax accounts (ADR-0063 § 16) — OSS VAT posted and reversed per Member State"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OssTaxAccountTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OssTaxSharesTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zy per-destination OSS tax accounts"; else fail "A3zy per-destination OSS tax accounts"; fi
  stage "A3zz Manual-service place of supply (ADR-0063 § 16) — taxed where performed, the ship-to"
  if dotnet test "$ROOT/src/Services/Ordering/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~ManualServicePlaceOfSupplyTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz manual-service place of supply"; else fail "A3zz manual-service place of supply"; fi
  stage "A3zs Checkout settles in the order's tenant (settlement_account_tenant) — own account, old-message fallback logged"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~CheckoutSettlementTenantTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zs checkout settles in the order's tenant"; else fail "A3zs checkout settles in the order's tenant"; fi
  stage "A3zp Payment vaults learn their member's email (payment_customer_email_backfill) — never overwritten, idempotent"
  if dotnet test "$ROOT/src/Services/Payments/tests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~PaymentCustomerEmailRecordTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tools/order-confirmed-backfill/tests" --no-build \
      --filter 'FullyQualifiedName~PaymentCustomerEmailBackfillTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zp payment vaults learn their member's email"; else fail "A3zp payment vaults learn their member's email"; fi

  stage "A3zn Support order ownership (support_order_ownership) — OrderConfirmed.UserId back-compat, factory, owner backfill"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OrderConfirmedOwnerContractTests' 2>&1 | grep -q 'Failed: *0' \
    && dotnet test "$ROOT/tools/order-confirmed-backfill/tests" --no-build \
      --filter 'FullyQualifiedName~SupportOrderOwnerBackfillTests|FullyQualifiedName~The_event_carries_the_owner_and_a_guest_order_none' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zn support order ownership"; else fail "A3zn support order ownership"; fi

  stage "A3zo .NET instrumentation — exceptions on spans, DB/messaging/stream spans, runtime meter, Kafka traceparent, Blazor ids"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~ServiceTelemetryInstrumentationTests|FullyQualifiedName~StreamTracePropagationTests|FullyQualifiedName~BlazorTelemetryTests|FullyQualifiedName~SecurityLogTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zo .NET instrumentation"; else fail "A3zo .NET instrumentation"; fi

  stage "A3zq GlitchTip error inbox (ADR-0067) — DSN-gated, release + trace id, scrubbed, client errors filtered, probe"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~ErrorTrackingTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zq error inbox (GlitchTip)"; else fail "A3zq error inbox (GlitchTip)"; fi

  stage "A3zr Continuous profiling (ADR-0068) — profiler gate + every .NET image carries the pinned, inert profiler"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~ProfilingTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zr continuous profiling (Pyroscope)"; else fail "A3zr continuous profiling (Pyroscope)"; fi

  stage "A3zs Shipping from a recorded quote (ADR-0071) — per-currency fallback, quote judgement, Fake quote currency"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~ShippingChargeTests|FullyQualifiedName~CarrierAdapterTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zs shipping from a recorded quote"; else fail "A3zs shipping from a recorded quote"; fi

  stage "A3zt Durable checkout timeout (ADR-0073) — saga deadline + the one expiry path, late expiries discarded"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~CheckoutStateMachineTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zt durable checkout timeout"; else fail "A3zt durable checkout timeout"; fi

  stage "A3zu Checkout idempotency (ADR-0074) — key rules + re-attach decision + the saga started before authorization"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~CheckoutIdempotencyTests|FullyQualifiedName~CheckoutStateMachineTests|FullyQualifiedName~CheckoutReattachAuthorizeTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zu checkout idempotency"; else fail "A3zu checkout idempotency"; fi

  stage "A3zz2 Early webhooks are retried, not lost (ADR-0075) — park + 409, redelivery books once, bounded backlog"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~EarlyWebhookTests|FullyQualifiedName~StripeDisputeWebhookTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz2 early webhooks retried, not lost"; else fail "A3zz2 early webhooks retried, not lost"; fi

  stage "A3zz3 Payments for cancelled orders are refunded (ADR-0076) — void on cancel, late success booked + refunded once"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~OrphanPaymentRefundTests|FullyQualifiedName~ProviderCancelTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz3 orphan payments refunded"; else fail "A3zz3 orphan payments refunded"; fi

  stage "A3zz4 RMA refunds include tax and attribute correctly (ADR-0077) — exclusive tax refunded, ledger = credit note, remainders"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~RmaRefundTaxTests|FullyQualifiedName~RefundReversalSplitTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz4 RMA refund tax + attribution"; else fail "A3zz4 RMA refund tax + attribution"; fi

  stage "A3zz5 Stock held at checkout (ADR-0078) — strict confirm, reservation lifecycle, tombstone"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~InventoryReservationTests|FullyQualifiedName~OrderingProblemsTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz5 stock held at checkout"; else fail "A3zz5 stock held at checkout"; fi

  stage "A3zz6 Product sellability (ADR-0079) — fail-closed rule, AsOf guard, F9 price lookup, F10 integer discount"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~ProductSellabilityTests|FullyQualifiedName~OrderingProblemsTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz6 product sellability"; else fail "A3zz6 product sellability"; fi

  stage "A3zz7 Shipping quotes from server-built parcels (ADR-0080) — packing rule, origins, cart signature"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~ParcelPackingTests|FullyQualifiedName~ParcelResolverTests|FullyQualifiedName~ShipmentPlanTests|FullyQualifiedName~ShippingChargeTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz7 shipping quotes from server-built parcels"; else fail "A3zz7 shipping quotes from server-built parcels"; fi

  stage "A3zz8 Rate limits key on the real client (ADR-0081) — signed client IP, trusted proxies only, per-account window"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~ClientIpSignatureTests|FullyQualifiedName~RateLimitPolicyTests|FullyQualifiedName~GatewayAuthRateLimitTests|FullyQualifiedName~TrustedForwardedHeadersTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz8 rate limits key on the real client"; else fail "A3zz8 rate limits key on the real client"; fi

  stage "A3zz9 Browser security headers + cookie policy (ADR-0082) — gateway/Blazor headers, HSTS rule, Secure cookies"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~SecurityHeadersTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz9 browser security headers + cookie policy"; else fail "A3zz9 browser security headers + cookie policy"; fi

  stage "A3zz10 Storefront visibility (ADR-0083) — policy, access token, password hash, Ordering gate + projection, unlock rate window"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~StorefrontVisibilityTests|FullyQualifiedName~StorefrontVisibilityProjectionTests|FullyQualifiedName~CheckoutGateTests|FullyQualifiedName~RateLimitPolicyTests|FullyQualifiedName~GatewayAuthRateLimitTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz10 storefront visibility"; else fail "A3zz10 storefront visibility"; fi

  stage "A3zz11 Portal sessions end for real (ADR-0084) — logout revokes, session re-check, forced change, antiforgery, fail-closed allowlist"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~AdminSessionTests|FullyQualifiedName~AdminIpAllowlistTests|FullyQualifiedName~SupplierSessionTests|FullyQualifiedName~RateLimitPolicyTests|FullyQualifiedName~GatewayAuthRateLimitTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz11 portal sessions end for real"; else fail "A3zz11 portal sessions end for real"; fi

  stage "A3zz12 Step-up MFA enforced (ADR-0085) — StepUpGate, gateway posture claim + cache eviction, TOTP replay + sealed secrets, Admin step-up retry"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~StepUpGateTests|FullyQualifiedName~StepUpClaimsTests|FullyQualifiedName~TotpTests|FullyQualifiedName~TotpSecretProtectorTests|FullyQualifiedName~StepUpGatewayClientTests|FullyQualifiedName~SecurityLogTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz12 step-up MFA enforced"; else fail "A3zz12 step-up MFA enforced"; fi

  stage "A3zz13 A long-lived dev stack stays usable (ADR-0087) — incremental import, catalog-import gateway route, connection pool budget"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~SampleDataImporterTests|FullyQualifiedName~GatewayConfigTests|FullyQualifiedName~ConnectionPoolBudgetTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz13 dev stack stays usable"; else fail "A3zz13 dev stack stays usable"; fi

  stage "A3zz14 Alert metrics (ADR-0089) — readiness heartbeat, outbox backlog sampler, refund outcome reasons"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~OpsAlertMetricsTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz14 alert metrics"; else fail "A3zz14 alert metrics"; fi

  stage "A3zz15 Payments tenant binding (ADR-0091) — four-eyes payout approval, tenant-bound refund execution, orphan refund tenant"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~SupplierPayableTests|FullyQualifiedName~RefundReversalSplitTests|FullyQualifiedName~OrphanPaymentRefundTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz15 payments tenant binding"; else fail "A3zz15 payments tenant binding"; fi

  stage "A3zz16 Webhook secrets platform-only + account-bound (ADR-0092) — signer binding rule, refused events book nothing, platform-only permission"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~WebhookSignatureBindingTests|FullyQualifiedName~RbacAndTenancyTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz16 webhook secrets account-bound"; else fail "A3zz16 webhook secrets account-bound"; fi

  stage "A3zz17 Admin tenant scoping (ADR-0093) — built-in roles locked, roles stay in their tenant, explicit platform staff, RMA refund tenant"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~RbacManagementServiceTests|FullyQualifiedName~SupplierClaimAuthTests|FullyQualifiedName~StepUpClaimsTests|FullyQualifiedName~RmaRefundAttributionTests|FullyQualifiedName~RmaRefundTaxTests|FullyQualifiedName~SupportOrderOwnerBackfillTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz17 admin tenant scoping"; else fail "A3zz17 admin tenant scoping"; fi

  stage "A3zz18 Refunds of disputed/charged-back/voided payments refused (ADR-0094) — PaymentDisputed reason, won dispute refundable, webhook race 409"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~RefundRefusalTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz18 refund refusals"; else fail "A3zz18 refund refusals"; fi

  stage "A3zz19 Subscriptions renew/cancel/refund safely (ADR-0096) — bill early, cancelled, same-UoW audit, 3DS voiding, closed-period refund, D2 reversal"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&(FullyQualifiedName~SubscriptionRenewSafetyTests|FullyQualifiedName~SubscriptionDunningTests|FullyQualifiedName~EntitlementRevocationTests)' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz19 subscription renew safety"; else fail "A3zz19 subscription renew safety"; fi

  stage "A3zz24 Admin UI safety (ADR-0104) — permission-gated buttons, resx completeness across the 6 locales"
  if dotnet test "$ROOT/src/Admin/tests/3commerce.Admin.Tests.csproj" --no-build \
      --filter 'FullyQualifiedName~AdminPermissionsTests|FullyQualifiedName~ResxCompletenessTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz24 admin UI safety"; else fail "A3zz24 admin UI safety"; fi

  stage "A3zz25 Storefront UX/SEO/a11y (ADR-0105) — locale completeness + client message namespaces"
  if ( cd "$ROOT/src/Storefront" && node scripts/check-messages.mjs >/dev/null 2>&1 ); then pass "A3zz25 storefront messages"; else fail "A3zz25 storefront messages"; fi

  stage "A3zz20 Stripe processing fee read from the balance transaction, booked once, never refunded (ADR-0097)"
  if dotnet test "$ROOT/3commerce.sln" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~ProcessingFeeTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz20 processing fee"; else fail "A3zz20 processing fee"; fi
  stage "A3zz21 Every admin mutation endpoint records an audit entry (ADR-0098) — source scan with listed exceptions"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~AdminMutationAuditGuardTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz21 admin mutation audit guard"; else fail "A3zz21 admin mutation audit guard"; fi
  stage "A3zz23 Read models keep the newer version (ADR-0100) — ties apply, an undated message is oldest once a version is held"
  if dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
      --filter 'Category!=Integration&FullyQualifiedName~ProjectionVersionTests' 2>&1 \
      | grep -q 'Failed: *0'; then pass "A3zz23 projection version rule"; else fail "A3zz23 projection version rule"; fi

  stage "A3zz22 Low-severity security: saved-card ownership, loopback-only compose ports, Helm NetworkPolicies + no guest/guest (ADR-0099)"
  local lowsec=1
  dotnet test "$ROOT/3commerce.sln" --no-build --filter 'Category!=Integration&FullyQualifiedName~SavedCardOwnershipTests' 2>&1 \
    | grep -q 'Failed: *0' || lowsec=0
  local cfg; cfg="$(RABBITMQ_PASSWORD=x GRAFANA_ADMIN_PASSWORD=x docker compose --profile "*" -f "$ROOT/docker-compose.yml" config 2>/dev/null)"
  # every published port that is not one of the public four is bound to loopback: count host_ip lines vs published lines
  [ "$(grep -c 'published:' <<<"$cfg")" -eq "$(( $(grep -c 'host_ip: 127.0.0.1' <<<"$cfg") + 4 ))" ] || lowsec=0
  if RABBITMQ_PASSWORD= docker compose --profile "*" -f "$ROOT/docker-compose.yml" -f "$ROOT/docker-compose.prod.yml" config >/dev/null 2>&1; then lowsec=0; fi
  if command -v helm >/dev/null 2>&1; then
    local p=(-f "$ROOT/deploy/helm/3commerce/values-prod.yaml" --set image.tag=0123456789abcdef --set postgres.externalHost=pg.example.internal)
    local r; r="$(helm template 3commerce "$ROOT/deploy/helm/3commerce" "${p[@]}" 2>/dev/null)"
    [ "$(grep -c 'kind: NetworkPolicy' <<<"$r")" -ge 5 ] && grep -q 'name: default-deny-ingress' <<<"$r" || lowsec=0
    grep -qi 'guest' <<<"$r" && lowsec=0
    [ "$(grep -c 'name: RABBIT_PASSWORD' <<<"$r")" -ge 14 ] || lowsec=0
    if helm template 3commerce "$ROOT/deploy/helm/3commerce" "${p[@]}" --set rabbitmq.credentialsSecret= >/dev/null 2>&1; then lowsec=0; fi
  fi
  if [ "$lowsec" = 1 ]; then pass "A3zz22 low-severity security"; else fail "A3zz22 low-severity security"; fi

  stage "A3zz26 Test hygiene — generated test inventory current, no unannotated fixed sleeps, no sync harness reads"
  if "$ROOT/scripts/check-test-hygiene.sh" --check >/dev/null 2>&1; then pass "A3zz26 test hygiene"; else fail "A3zz26 test hygiene (run scripts/check-test-hygiene.sh)"; fi

  stage "A3zz27 Untested parts get tests — consumer coverage guard, CLI, Notifications worker, new consumer tests"
  local e15=1
  dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build \
    --filter 'Category!=Integration&(FullyQualifiedName~ConsumerTestCoverageGuardTests|FullyQualifiedName~TestHygieneTests)' 2>&1 \
    | grep -q 'Failed: *0' || e15=0
  dotnet test "$ROOT/src/Cli/tests" --no-build 2>&1 | grep -q 'Failed: *0' || e15=0
  dotnet test "$ROOT/src/Workers/Notifications/tests" --no-build 2>&1 | grep -q 'Failed: *0' || e15=0
  dotnet test "$ROOT/3commerce.sln" --no-build \
    --filter 'Category!=Integration&(FullyQualifiedName~ReturnedGoodsValuedConsumerTests|FullyQualifiedName~RefundPostingConsumerTests|FullyQualifiedName~EuDistanceRenewalConsumerTests|FullyQualifiedName~FulfillmentConsumerTests|FullyQualifiedName~WorkflowProjectionConsumerTests)' 2>&1 \
    | grep -q 'Failed: *0' || e15=0
  if [ "$e15" = 1 ]; then pass "A3zz27 untested parts get tests"; else fail "A3zz27 untested parts get tests"; fi

  stage "A3zz28 Portal i18n completeness (ADR-0104, audit E19) — Admin + SupplierPortal resx: every key, no dead keys, placeholders"
  local e19=1
  dotnet test "$ROOT/src/Admin/tests/3commerce.Admin.Tests.csproj" --no-build --filter 'FullyQualifiedName~ResxCompletenessTests' 2>&1 \
    | grep -q 'Failed: *0' || e19=0
  dotnet test "$ROOT/src/SupplierPortal/tests/3commerce.SupplierPortal.Tests.csproj" --no-build \
    --filter 'FullyQualifiedName~SupplierResxCompletenessTests' 2>&1 | grep -q 'Failed: *0' || e19=0
  if [ "$e19" = 1 ]; then pass "A3zz28 portal i18n completeness"; else fail "A3zz28 portal i18n completeness"; fi

  stage "A4–A6  Integration tests (Testcontainers — Docker required)"
  local out; out="$(dotnet test "$ROOT/tests/3commerce.IntegrationTests" --no-build --filter 'Category=Integration' 2>&1)"
  # The whole run is kept: a one-off failure must be diagnosable after the fact, not only by a rerun that passes.
  mkdir -p "$ROOT/.run" && printf '%s\n' "$out" >"$ROOT/.run/e2e-integration.log"
  # A fixture teardown failure (e.g. TestHostTracker: a test left a service host running) still prints
  # "Failed: 0" but exits non-zero, so check for it explicitly.
  if grep -q 'Failed: *0' <<<"$out" && ! grep -q 'Cleanup Failure' <<<"$out"; then
    local n; n="$(grep -oE 'Passed: *[0-9]+' <<<"$out" | grep -oE '[0-9]+' | tail -1)"
    pass "A4–A6 integration ($n passed)"
  else
    fail "A4–A6 integration"; grep -E 'Failed!|\[FAIL\]|Cleanup Failure' <<<"$out" | head -5
    # Each failed test's own block from the console logger ("  Failed <name> [<time>]", "Error Message:", "Stack
    # Trace:"): up to 30 message lines and the first 8 stack frames (the test's own is among them), at most 5 tests.
    awk '
      /^  Failed [A-Za-z_]/                { if (++shown > 5) exit; show = 1; stack = 0; frames = 0; lines = 0; print; next }
      !show                                { next }
      /^  Stack Trace:/                    { stack = 1; print; next }
      stack && (/^     at / || /^--- End of /) { if (++frames <= 8) print; next }
      stack                                { show = 0; next }
      /^  (Passed|Skipped) / || /^(Passed|Failed)!/ || /^(info|warn|fail|dbug|trce|crit): / { show = 0; next }
                                           { if (++lines <= 30) print }
    ' <<<"$out"
    echo "  full output: .run/e2e-integration.log"
  fi

  stage "A7  Storefront typecheck + build"
  # Storefront package manager = pnpm (ADR-0070); .modules.yaml marks a pnpm-installed node_modules.
  if ! command -v pnpm >/dev/null 2>&1; then
    fail "A7 pnpm not installed (the storefront uses pnpm — run: npm install -g pnpm@$(sed -n 's/.*"packageManager": *"pnpm@\([^"]*\)".*/\1/p' "$ROOT/src/Storefront/package.json"))"
  elif ( require_storefront_deps "$ROOT/src/Storefront" ); then   # subshell: it `exit 1`s on a failed install
    ( cd "$ROOT/src/Storefront" && pnpm exec tsc --noEmit >/dev/null 2>&1 ) && pass "A7a tsc clean" || fail "A7a tsc"
    # Own build dir: `next build` rewrites its output wholesale, and sharing .next with a running
    # `next dev` pulls chunks out from under it (every page 500s with MODULE_NOT_FOUND).
    ( cd "$ROOT/src/Storefront" && NEXT_DIST_DIR=.next-verify pnpm build >/dev/null 2>&1 ) && pass "A7b next build" || fail "A7b next build"
    # Browser source maps are built but moved out of the served dir by the postbuild step (never public).
    if [[ -d "$ROOT/src/Storefront/.next-verify/sourcemaps" ]] && [[ -z "$(find "$ROOT/src/Storefront/.next-verify/static" -name '*.map' 2>/dev/null | head -1)" ]]; then
      pass "A7c source maps built, none under the served static dir"
    else
      fail "A7c source maps (expected .next-verify/sourcemaps and no .map under .next-verify/static)"
    fi
    # Telemetry scrubber + helpers (pure; no stack, no browser launched).
    ( cd "$ROOT/src/Storefront" && pnpm exec playwright test e2e/telemetry-scrub.spec.ts --project=storefront --reporter=line >/tmp/3c-telemetry-unit.log 2>&1 ) \
      && pass "A7d telemetry scrubber unit spec" || { fail "A7d telemetry scrubber unit spec"; tail -20 /tmp/3c-telemetry-unit.log; }
    # Client-IP signer + X-Forwarded-For resolution (pure half of the spec; the live half runs in L20).
    ( cd "$ROOT/src/Storefront" && pnpm exec playwright test e2e/client-ip-forwarding.spec.ts --project=storefront --grep "pure" --reporter=line >/tmp/3c-client-ip-unit.log 2>&1 ) \
      && pass "A7e client-IP forwarding unit spec" || { fail "A7e client-IP forwarding unit spec"; tail -20 /tmp/3c-client-ip-unit.log; }
    ( cd "$ROOT/src/Storefront" && pnpm exec playwright test e2e/jsonld-xss.spec.ts --project=storefront --grep "safeJsonLd" --reporter=line >/tmp/3c-jsonld-unit.log 2>&1 ) \
      && pass "A7f JSON-LD escaping unit spec" || { fail "A7f JSON-LD escaping unit spec"; tail -20 /tmp/3c-jsonld-unit.log; }
  else
    fail "A7 storefront deps could not be installed (run: cd src/Storefront && pnpm install --frozen-lockfile)"
  fi

  stage "A8  Vulnerable package scan"
  if dotnet list "$ROOT/3commerce.sln" package --vulnerable --include-transitive 2>&1 | grep -q 'has the following vulnerable'; then
    fail "A8 vulnerable packages found"
  else
    pass "A8 no vulnerable packages"
  fi

  stage "A8b pnpm vulnerable package scan (storefront, production deps)"
  if ( cd "$ROOT/src/Storefront" && pnpm audit --prod --audit-level high >/tmp/3c-pnpm-audit.log 2>&1 ); then
    pass "A8b no high/critical storefront vulnerabilities (production deps)"
  else
    fail "A8b storefront vulnerabilities found (pnpm audit)"; tail -30 /tmp/3c-pnpm-audit.log
  fi

  stage "A9  Backup/restore drill (throwaway Postgres containers)"
  if cmp -s "$ROOT/scripts/db-backup.sh" "$ROOT/deploy/helm/3commerce/files/db-backup.sh" \
     && cmp -s "$ROOT/infra/postgres/init-databases.sql" "$ROOT/deploy/helm/3commerce/files/init-databases.sql"; then
    pass "A9 Helm chart copies of db-backup.sh + init-databases.sql match the sources"
  else
    fail "A9 deploy/helm/3commerce/files/{db-backup.sh,init-databases.sql} drifted — cp scripts/db-backup.sh infra/postgres/init-databases.sql into the chart files/"
  fi
  if docker info >/dev/null 2>&1; then
    if "$ROOT/scripts/backup-drill.sh" >/tmp/3c-backup-drill.log 2>&1; then pass "A9 $(tail -1 /tmp/3c-backup-drill.log)"
    else fail "A9 backup/restore drill"; tail -20 /tmp/3c-backup-drill.log; fi
  else
    echo "  SKIP A9 drill (docker not available)"
  fi

  stage "A9b Release tooling (promote gates, git/gh hang guards, prod key set — hermetic)"
  if "$ROOT/scripts/tests/release-tooling.sh" >/tmp/3c-release-tooling.log 2>&1; then pass "A9b $(tail -1 /tmp/3c-release-tooling.log)"
  else fail "A9b release tooling"; grep -E 'FAIL|\|' /tmp/3c-release-tooling.log | tail -30; fi
}

# ── Live full-stack smoke ────────────────────────────────────────────────────
wait_health() { # port — up to ~120s (cold .NET start of 8 processes on a slow CI runner)
  for _ in $(seq 1 60); do curl -fsS "localhost:$1/health/ready" >/dev/null 2>&1 && return 0; sleep 2; done
  return 1
}

wait_http() { # url (waits up to ~120s — covers the storefront production build)
  for _ in $(seq 1 60); do curl -fsS -o /dev/null "$1" 2>/dev/null && return 0; sleep 2; done
  return 1
}

# Is a dev stack already up? full → run the live checks AGAINST it (never build over it, never tear it
# down); none → boot our own and tear down only what we started; partial → refuse, because booting a second
# copy over half a stack is how ports get stolen and a running dev storefront's .next gets rebuilt from under it.
stack_state() {
  local up=0 total=0 p
  curl -fsS -o /dev/null -m 3 "$GATEWAY/health" 2>/dev/null && up=$((up+1)); total=$((total+1))
  for p in 3000 5200 5300; do
    total=$((total+1))
    curl -s -o /dev/null -m 5 "http://localhost:$p/" 2>/dev/null && [[ -n "$(lsof -nP -iTCP:$p -sTCP:LISTEN -t 2>/dev/null)" ]] && up=$((up+1))
  done
  if (( up == total )); then echo full; elif (( up == 0 )); then echo none; else echo partial; fi
}

# Stops exactly what this run started — the app processes, then (if this run brought it up) the whole infra set —
# and nothing else. Runs once: at the end of run_live, or from the INT/TERM trap.
LIVE_TORN=0 APP_BOOTED=0
live_teardown() {
  (( LIVE_TORN )) && return 0; LIVE_TORN=1
  if (( APP_BOOTED )); then
    stage "Tearing down"
    "$ROOT/scripts/run-all.sh" stop >/dev/null 2>&1
    # By port, gracefully (TERM then KILL) — never `pkill -f <pattern>`, which also hit processes this run
    # did not start (a developer's own storefront/admin), and is the hazard dev-down.sh documents.
    reap_port 3000 storefront; reap_port 5200 admin; reap_port 5300 supplier-portal
    echo "  services + frontends this run started are stopped"
  elif (( STACK_OWNED )); then
    stage "Tearing down"
    echo "  app stack: never booted, so nothing to stop."
  else
    stage "Leaving the reused stack running"
    echo "  app stack: nothing started, so nothing stopped."
  fi
  if (( INFRA_OWNED )); then
    if infra_down >"$ROOT/.run/e2e-infra.log" 2>&1; then
      echo "  infra: this run brought it up, so it is now fully down again (data volume kept)"
    else
      fail "teardown: infra NOT fully down (see .run/e2e-infra.log)"; tail -15 "$ROOT/.run/e2e-infra.log"
    fi
  else
    echo "  infra: was already fully up — left running, exactly as found"
  fi
}

run_live() {
  STACK_OWNED=1; INFRA_OWNED=0
  LIVE_START_ISO="$(date -u '+%Y-%m-%dT%H:%M:%S')"   # L20c: only error-inbox issues seen during THIS run count
  mkdir -p "$ROOT/.run"
  infra_load || { fail "live: cannot read the infra set (docker compose config failed)"; return; }
  local infra irc
  infra="$(infra_state)"; irc=$?
  case $irc in
    0) ;;
    1) INFRA_OWNED=1 ;;
    2)
      stage "Refusing: the infra is PARTIAL"
      echo "  $infra"
      echo "  The infra is all-or-nothing (scripts/lib/infra.sh). Heal it to full with scripts/dev-up.sh, or take it"
      echo "  fully down with scripts/dev-down.sh, then re-run — never run the suite on half an infra."
      fail "live: partial infra (refused rather than run on it)"
      return
      ;;
    *)
      stage "Refusing: infra state unknown"
      echo "  $infra"
      fail "live: infra state unknown ($infra)"
      return
      ;;
  esac
  case "$(stack_state)" in
    full)
      if (( INFRA_OWNED )); then
        stage "Refusing: the app stack is up but the infra is DOWN"
        echo "  gateway + frontends answer while no infra container runs — bring the stack fully down"
        echo "  (scripts/dev-down.sh) or fully up (scripts/dev-up.sh --with-frontends), then re-run."
        fail "live: app stack up on a down infra (refused)"
        return
      fi
      STACK_OWNED=0
      stage "Reusing the running stack"
      echo "  gateway + storefront + admin + supplier portal are already up — running the live checks AGAINST"
      echo "  them: no build, no migrations, no restarts, and no teardown (the stack stays exactly as it was)."
      ;;
    partial)
      stage "Refusing: a PARTIAL stack is running"
      echo "  Some of gateway :8080 / storefront :3000 / admin :5200 / supplier :5300 are up and some are not."
      echo "  Either bring it fully up (scripts/dev-up.sh --with-frontends) or down (scripts/dev-down.sh), then re-run."
      fail "live: partial stack (refused rather than boot over it)"
      return
      ;;
  esac
  trap 'live_teardown; exit 130' INT TERM

  stage "L1  Infra (all-or-nothing — the $INFRA_SET set, scripts/lib/infra.sh)"
  if (( INFRA_OWNED )); then
    echo "  infra is DOWN — bringing the whole set up (and taking it fully down again at the end)"
    if infra_up >"$ROOT/.run/e2e-infra.log" 2>&1; then
      pass "L1a infra fully up ($(tail -1 "$ROOT/.run/e2e-infra.log" | sed 's/^ *infra: //'))"
    else
      fail "L1a infra NOT fully up (see .run/e2e-infra.log)"; tail -20 "$ROOT/.run/e2e-infra.log"
      live_teardown; trap - INT TERM
      return
    fi
  else
    pass "L1a infra already fully up — using it, leaving it up"
  fi

  if (( STACK_OWNED )); then
  # Wait up to ~180s for the init script to create all service databases (slow/loaded CI
  # runners create them sequentially; use the loop's own count so a late-landing
  # database isn't missed by a single-shot re-count).
  expected="$(grep -c '^CREATE DATABASE' "$ROOT/infra/postgres/init-databases.sql")"
  dbcount=0
  for _ in $(seq 1 90); do
    dbcount="$(docker exec 3commerce-postgres psql -U postgres -tc '\l' 2>/dev/null | grep -c '_db')"
    [[ "$dbcount" == "$expected" ]] && break; sleep 2
  done
  [[ "$dbcount" == "$expected" ]] && pass "L1 $expected service databases" || fail "L1 service databases (saw '$dbcount', expected '$expected')"

  stage "Applying migrations"
  # ALL db-owning services (mirrors dev-up.sh / scripts/lib/services.sh) — not just the seven core ones.
  # Audit, Workflow, Marketing, Usage, Pricing and Entitlement do NOT self-migrate at startup, so leaving
  # them out left their DBs table-less: /api/audit/admin/audit and /api/workflow/admin/workflow/runs 500,
  # which crashes the (unguarded) Mission Control load → every commerce/revenue tile reads 0; and the
  # marketing/usage job endpoints 500, so the scheduled-jobs monitor lists no jobs. The L20 admin specs
  # (per-currency revenue, variable-decimals, scheduled jobs + run-now) assert that data, so migrate the lot.
  for svc in Identity Catalog Entity Ordering Payments Fulfillment Support Marketing Pricing Audit Workflow Entitlement Usage; do
    dotnet ef database update -p "$ROOT/src/Services/$svc/Infrastructure" -s "$ROOT/src/Services/$svc/Api" >/dev/null 2>&1 \
      && printf '  migrated %s\n' "$svc" || printf '  (migrate %s skipped/failed)\n' "$svc"
  done

  stage "Booting services"
  APP_BOOTED=1
  mkdir -p "$ROOT/.run"
  GIT_SHA="$(release_revision)" dotnet build "$ROOT/3commerce.sln" >/dev/null 2>&1
  : > "$ROOT/.run/notifications.log" 2>/dev/null || true
  "$ROOT/scripts/run-all.sh" start >/dev/null
  # Wait for service health BEFORE the CPU-heavy storefront build (avoids startup contention).
  local ok=1; for p in 5101 5102 5103 5104 5105 5106 5107; do wait_health "$p" || ok=0; done
  [[ $ok == 1 ]] && pass "L2 seven services /health/ready" || { fail "L2 service health"; for s in "$ROOT"/.run/*.log; do echo "--- $s"; tail -15 "$s"; done; }

  stage "Booting storefront + admin + supplier portal"
  # Storefront telemetry (audit P1-2/P1-3): SSR spans to the collector's OTLP/HTTP port, browser RUM relayed to its
  # faro receiver (fails soft without one), and an explicit deployment.environment.name — a production server with
  # none counts as prod, which would turn the /probe/* error probes off (CI's job env already says `ci`).
  ( cd "$ROOT/src/Storefront" && GIT_SHA="$(release_revision)" NEXT_DIST_DIR=.next-verify pnpm build >/tmp/3c-sf-build.log 2>&1 \
      && NEXT_DIST_DIR=.next-verify GATEWAY_URL="$GATEWAY" \
         OTEL_RESOURCE_ATTRIBUTES="${OTEL_RESOURCE_ATTRIBUTES:-deployment.environment.name=dev}" \
         OTEL_EXPORTER_OTLP_ENDPOINT="${STOREFRONT_OTLP_ENDPOINT-http://localhost:4318}" \
         FARO_RECEIVER_URL="${FARO_RECEIVER_URL-http://localhost:8027/}" \
         SENTRY_DSN="${STOREFRONT_SENTRY_DSN-$(glitchtip_dsn storefront)}" \
         CLIENT_IP_SIGNING_KEY="$(client_ip_signing_key)" \
         pnpm start:standalone >"$ROOT/.run/storefront.log" 2>&1 & )
  # Run the managed DLLs directly (no apphost — the solution build doesn't always emit one in CI).
  local admin_dll="$ROOT/src/Admin/bin/Debug/net10.0/3commerce.Admin.dll"
  if [[ -f "$admin_dll" ]]; then
    ( OTEL_EXPORTER_OTLP_ENDPOINT="${OTEL_EXPORTER_OTLP_ENDPOINT-http://localhost:4317}" SENTRY_DSN="${SENTRY_DSN-$(glitchtip_dsn backend)}" ASPNETCORE_URLS="http://localhost:5200" ASPNETCORE_ENVIRONMENT=Development dotnet "$admin_dll" >"$ROOT/.run/admin.log" 2>&1 & )
  else
    echo "  WARNING: admin DLL not found at $admin_dll — admin E2E will be skipped"
  fi
  # --contentRoot: the portal reads its appsettings.json from the content root, which defaults to the CURRENT directory
  # ($ROOT) for `dotnet <dll>` — without it Localization:SupportedCultures is unset and the switcher offers only English
  # (audit E19). `dotnet run` (run-all.sh) and the container (WORKDIR /app) already start in the right directory.
  local supplier_dll="$ROOT/src/SupplierPortal/bin/Debug/net10.0/3commerce.SupplierPortal.dll"
  if [[ -f "$supplier_dll" ]]; then
    ( OTEL_EXPORTER_OTLP_ENDPOINT="${OTEL_EXPORTER_OTLP_ENDPOINT-http://localhost:4317}" SENTRY_DSN="${SENTRY_DSN-$(glitchtip_dsn backend)}" ASPNETCORE_URLS="http://localhost:5300" ASPNETCORE_ENVIRONMENT=Development dotnet "$supplier_dll" --contentRoot "$ROOT/src/SupplierPortal" >"$ROOT/.run/supplier-portal.log" 2>&1 & )
  else
    echo "  WARNING: supplier portal DLL not found at $supplier_dll — supplier E2E will be skipped"
  fi

  else
    # Reusing: still PROVE the running services are healthy rather than assuming it.
    local ok=1; for p in 5101 5102 5103 5104 5105 5106 5107; do wait_health "$p" || ok=0; done
    [[ $ok == 1 ]] && pass "L2 seven services /health/ready" || fail "L2 service health"
  fi

  stage "L2b Release identity (ADR-0064)"
  # Every service logs "Release identity: service.name=… service.version=… vcs.ref.head.revision=<sha> …" once at
  # startup — the same attributes its OTel resource exports. bare-run opens .run/<svc>.log with '>', so the line
  # of the RUNNING generation is the first one in the file.
  local rel_line rel_rev rel_head
  rel_line="$(grep -a -m1 'Release identity:' "$ROOT/.run/catalog.log" 2>/dev/null || true)"
  rel_rev="$(grep -oE 'vcs\.ref\.head\.revision=[0-9a-f]{40}' <<<"$rel_line" | cut -d= -f2 || true)"
  rel_head="$(git -C "$ROOT" rev-parse HEAD 2>/dev/null || true)"
  if [[ -z "$rel_line" ]]; then
    fail "L2b release identity (no 'Release identity:' line in .run/catalog.log)"
  elif ! grep -qE 'service\.version=[^ ]+ .*deployment\.environment\.name=[^ ]+' <<<"$rel_line"; then
    fail "L2b release identity (version/environment missing: ${rel_line##*Release identity: })"
  elif (( APP_BOOTED )); then
    if [[ -n "$rel_head" && "$rel_rev" == "$rel_head" ]]; then
      pass "L2b catalog stamped with the commit this run built (${rel_head:0:7})"
    else
      fail "L2b release identity (catalog reports '${rel_rev:-none}', this run built '${rel_head:-?}')"
    fi
  elif [[ -n "$rel_rev" ]]; then
    if [[ "$rel_rev" == "$rel_head" ]]; then
      pass "L2b reused stack stamped ${rel_rev:0:7} (= HEAD)"
    else
      pass "L2b reused stack stamped ${rel_rev:0:7} (HEAD is ${rel_head:0:7} — the running stack was built earlier)"
    fi
  else
    fail "L2b release identity (reused stack carries no commit SHA: ${rel_line##*Release identity: })"
  fi

  stage "L3–L4  Gateway routing"
  # Only a PONG written AFTER this ping counts. On a reused stack the log already holds earlier PONGs (a stale
  # match would pass instantly), and bare-run opens logs with '>' so truncating one under a live writer just
  # leaves a NUL-filled gap — so remember the size now and search only what is appended after it.
  local pong_from; pong_from=$(( $(wc -c < "$ROOT/.run/notifications.log" 2>/dev/null || echo 0) + 1 ))
  check "L3 ping-pong via gateway → worker" "PONG received" bash -c \
    "curl -fsS -X POST $GATEWAY/api/catalog/ping >/dev/null; for _ in \$(seq 1 60); do if tail -c +$pong_from '$ROOT/.run/notifications.log' 2>/dev/null | grep -aq 'PONG received'; then tail -c +$pong_from '$ROOT/.run/notifications.log' | grep -a 'PONG received' | tail -1; exit 0; fi; sleep 1; done; exit 1"
  check "L4 gateway blocks internal health" "404" bash -c \
    "curl -s -o /dev/null -w '%{http_code}' $GATEWAY/api/ordering/health/ready"
  check "L4b gateway blocks internal service routes (introspection)" "404" bash -c \
    "curl -s -o /dev/null -w '%{http_code}' -X POST $GATEWAY/api/identity/internal/introspection -H 'content-type: application/json' -d '{\"token\":\"x\"}'"
  # Malformed body on purpose: Identity itself would answer 400 here (and 401 to the introspection above), so only
  # the gateway's block yields 404 — an unknown principal would ALSO be a PDP 404 and prove nothing.
  check "L4b gateway blocks internal service routes (PDP)" "404" bash -c \
    "curl -s -o /dev/null -w '%{http_code}' -X POST $GATEWAY/api/identity/internal/authz/decide -H 'content-type: application/json' -d 'not-json'"

  stage "L5–L8  Auth lifecycle"
  local jar=/tmp/3c-e2e-cookies.txt; rm -f "$jar"
  local email="e2e-$(date +%s)@example.com"
  local b1 b2
  b1="$(curl -s -X POST $GATEWAY/api/identity/register -H 'content-type: application/json' -d "{\"email\":\"$email\",\"password\":\"a-strong-password\"}")"
  b2="$(curl -s -X POST $GATEWAY/api/identity/register -H 'content-type: application/json' -d "{\"email\":\"$email\",\"password\":\"a-strong-password\"}")"
  [[ "$b1" == "$b2" && -n "$b1" ]] && pass "L5 register no-enumeration" || fail "L5 register"
  sleep 3
  local token; token="$(grep -aoE 'verify-email\?token=[A-Za-z0-9_-]+' "$ROOT/.run/notifications.log" | tail -1 | cut -d= -f2)"
  check "L6 verify-email" "verified" bash -c \
    "curl -s -X POST $GATEWAY/api/identity/verify-email -H 'content-type: application/json' -d '{\"token\":\"$token\"}'"
  curl -s -c "$jar" -X POST $GATEWAY/api/identity/login -H 'content-type: application/json' -d "{\"email\":\"$email\",\"password\":\"a-strong-password\"}" >/dev/null
  check "L7a /me with cookie → 200" "200" bash -c "curl -s -o /dev/null -w '%{http_code}' -b '$jar' $GATEWAY/api/identity/me"
  check "L7b /me without cookie → 401" "401" bash -c "curl -s -o /dev/null -w '%{http_code}' $GATEWAY/api/identity/me"
  check "L8 add address → 201" "201" bash -c \
    "curl -s -o /dev/null -w '%{http_code}' -b '$jar' -X POST $GATEWAY/api/identity/me/addresses -H 'content-type: application/json' -d '{\"name\":\"E2E\",\"line1\":\"1 St\",\"city\":\"Berlin\",\"postcode\":\"10115\",\"country\":\"DE\"}'"

  stage "L9–L12  Catalog: RBAC, import, search"
  local admin=/tmp/3c-e2e-admin.txt; rm -f "$admin"
  curl -s -c "$admin" -X POST $GATEWAY/api/identity/login -H 'content-type: application/json' -d '{"email":"admin@3commerce.local","password":"dev-admin-password-1"}' >/dev/null
  check "L9a customer → 403 on admin" "403" bash -c "curl -s -o /dev/null -w '%{http_code}' -b '$jar' -X POST $GATEWAY/api/catalog/admin/import-runs"
  local imp; imp="$(curl -s -b "$admin" -X POST $GATEWAY/api/catalog/admin/import-runs)"
  local acc rej; acc="$(grep -oE '"accepted":[0-9]+' <<<"$imp" | grep -oE '[0-9]+')"; rej="$(grep -oE '"rejected":[0-9]+' <<<"$imp" | grep -oE '[0-9]+')"
  # Count is configurable (Importer:TargetRows); just require it worked. The 10k+rejection
  # scale is asserted by the CatalogSearchTests integration test (FR-1).
  { [[ "${acc:-0}" -gt 0 ]] && pass "L10 import (${acc} accepted/${rej:-0} rejected)"; } || fail "L10 import (acc=${acc:-?} rej=${rej:-?})"
  check "L11a exact search has total" "X-Total-Count" bash -c "curl -s -D - -o /dev/null '$GATEWAY/api/catalog/products?q=Headphones&pageSize=3'"
  check "L11b typo fallback" "Headphones" bash -c "curl -s '$GATEWAY/api/catalog/products?q=hedphones&pageSize=3'"
  check "L11c category+attr filter ok" "200" bash -c "curl -s -o /dev/null -w '%{http_code}' '$GATEWAY/api/catalog/products?category=audio&attrs=color:black'"
  local slug; slug="$(curl -s "$GATEWAY/api/catalog/products?q=Speaker&pageSize=1" | grep -oE '"slug":"[^"]+"' | head -1 | cut -d'"' -f4)"
  check "L11d product detail" "variants" bash -c "curl -s '$GATEWAY/api/catalog/products/$slug'"
  local p95; p95="$(for i in $(seq 1 30); do curl -s -o /dev/null -w '%{time_total}\n' "$GATEWAY/api/catalog/products?q=wireless+speaker&page=$i"; done | sort -n | awk '{a[NR]=$1} END{print a[int(NR*0.95)]}')"
  awk "BEGIN{exit !($p95 < 0.5)}" && pass "L12 search p95 ${p95}s < 0.5s" || fail "L12 search p95 ${p95}s"

  stage "L13  Logout + password reset"
  check "L13a logout → 204" "204" bash -c "curl -s -o /dev/null -w '%{http_code}' -b '$jar' -X POST $GATEWAY/api/identity/logout"
  curl -s -X POST $GATEWAY/api/identity/password-reset/request -H 'content-type: application/json' -d "{\"email\":\"$email\"}" >/dev/null
  sleep 3
  local rt; rt="$(grep -aoE 'reset-password\?token=[A-Za-z0-9_-]+' "$ROOT/.run/notifications.log" | tail -1 | cut -d= -f2)"
  curl -s -X POST $GATEWAY/api/identity/password-reset/confirm -H 'content-type: application/json' -d "{\"token\":\"$rt\",\"newPassword\":\"brand-new-password-9\"}" >/dev/null
  check "L13b login with new password" "200" bash -c \
    "curl -s -o /dev/null -w '%{http_code}' -X POST $GATEWAY/api/identity/login -H 'content-type: application/json' -d '{\"email\":\"$email\",\"password\":\"brand-new-password-9\"}'"

  stage "Seeding demo data (--profile full)"
  # Seed AFTER the L5–L13 auth/catalog smoke, not before it. Those checks need no demo data — and the seed
  # drives all 13 services hard (hundreds of registrations/logins/orders → an outbox + DB-connection burst),
  # which on a 2-vCPU CI runner transiently saturates the stack. Run before L5, that burst was still draining
  # when the rapid-fire auth checks fired, so register/login intermittently timed out and L5–L13 (+ the
  # admin-jar-dependent L10/L19) failed — while the same checks pass on a quiescent stack. Seeding here lets
  # L1–L13 run clean, then a settle drains the burst before the storefront/money/L20 stages that DO need the
  # demo data (multi-currency storefronts, Demo Supplier, scenario products, attributed orders/ledger, and
  # .run/dev-dummy-data/fixtures.json). The background storefront build (started above) finishes during it.
  local seeded_now=0
  if (( ! STACK_OWNED )) && [[ -s "$ROOT/.run/dev-dummy-data/fixtures.json" ]]; then
    # A REUSED stack that is already seeded keeps its data and its manifest. Re-seeding it deleted the
    # manifest the running stack was seeded with (and the demo logins in it) and piled a second full dataset
    # on top, whose projections were still draining when L20 started: the admin money/ledger specs then
    # raced it (5 failures that all passed on the settled stack). Specs read the existing, settled manifest.
    pass "Seed full demo data (reused stack already seeded — kept its data and manifest)"
  else
    rm -rf "$ROOT/.run/dev-dummy-data"   # never let a stale manifest from a prior run drive the specs
    if GATEWAY="$GATEWAY" "$ROOT/scripts/dev-dummy-data.sh" --profile full --gateway "$GATEWAY" >/tmp/3c-seed.log 2>&1; then
      pass "Seed full demo data ($(grep -oE 'step classifications:.*' /tmp/3c-seed.log | tail -1))"; seeded_now=1
    else
      fail "Seed full demo data"; tail -25 /tmp/3c-seed.log
    fi
  fi
  # Settle: let the seed's outbox/projection burst drain and every service report ready again before the
  # storefront + money-flow stages read the just-seeded state (avoids a post-seed saturation false-negative).
  local settle_ok=1; for p in 5101 5102 5103 5104 5105 5106 5107; do wait_health "$p" || settle_ok=0; done
  [[ $settle_ok == 1 ]] && echo "  services healthy after seed" || echo "  WARNING: a service was slow to re-report ready after seed"
  sleep 10

  # L13s (audit E18, money L-1): every order row the seed produced — checkout-made AND the raw-SQL Cancelled demo
  # copy (seed-monitor-demo.sh) — reads like a real order. A reused, already-seeded stack kept rows from earlier
  # runs (and earlier code), so it is only judged when this run seeded it.
  if (( ! seeded_now )); then
    skip "L13s seeded orders hold the order identities — reused, already-seeded stack"
  else
    local badorders
    badorders="$(docker exec 3commerce-postgres psql -U postgres -d ordering_db -tAc 'SELECT count(*) FROM ordering."Orders" o
      LEFT JOIN (SELECT "OrderId", count(*) n, sum("UnitPriceMinor"*"Quantity"-"DiscountMinor") net, sum("TaxMinor") tax
                 FROM ordering."OrderLines" GROUP BY 1) l ON l."OrderId"=o."Id"
      WHERE uuid_extract_version(o."Id") <> 7 OR l.n IS NULL
         OR o."GrossMinor" <> o."NetMinor" + o."ShippingMinor" + CASE WHEN o."TaxInclusive" THEN 0 ELSE o."TaxMinor" END
         OR o."NetMinor" <> l.net OR o."TaxMinor" <> l.tax + o."ShippingTaxMinor"' 2>/dev/null | tr -d '[:space:]')"
    [[ "$badorders" == "0" ]] && pass "L13s seeded orders hold the order identities (UUIDv7, lines, gross/net/tax)" \
      || fail "L13s seeded orders hold the order identities (${badorders:-query failed} violating row(s))"
  fi

  stage "L14  Storefront SSR"
  wait_http "$STOREFRONT/" || fail "L14 storefront did not come up"
  # rev_5/F5: the bare root lists nothing until a storefront is pinned (locally via a /{slug} landing that
  # sets the 3c_storefront cookie; in prod by Host). Pin the first demo store the public config resolves,
  # then browse WITH that cookie against the store's OWN published catalog. When no demo storefront is
  # published (e.g. an import-only seed), skip the SSR product checks rather than fail on an empty root.
  local sfjar=/tmp/3c-e2e-sf.txt; rm -f "$sfjar"; local sfslug="" sfid="" sfcur="" sfship=""
  for s in au eu us; do
    local cfg; cfg="$(curl -fsS "$GATEWAY/api/catalog/storefronts/public?slug=$s" 2>/dev/null)" || continue
    if [[ -n "$cfg" ]]; then
      sfid="$(grep -oE '"id":"[^"]+"' <<<"$cfg" | head -1 | cut -d'"' -f4)"
      # The store's currency and a destination it serves: the money flow (L15/L16) shops on THIS store like a
      # real shopper, since checkout refuses a cart in another currency or not sellable there (ADR-0059).
      # shipTo = the first allowlisted country, or the currency's home country when the store ships worldwide.
      read -r sfcur sfship < <(python3 -c '
import json, sys
s = json.load(sys.stdin)
cur = s.get("currency") or "EUR"
home = {"AUD": "AU", "EUR": "DE", "USD": "US", "CAD": "CA", "GBP": "GB", "CNY": "CN", "JPY": "JP", "KWD": "KW"}
print(cur, (s.get("shipToCountries") or [None])[0] or home.get(cur, "AU"))' <<<"$cfg" 2>/dev/null)
      curl -s -c "$sfjar" "$STOREFRONT/$s" >/dev/null; sfslug="$s"; break
    fi
  done
  if [[ -n "$sfslug" ]]; then
    # Derive the product slug from THIS store's home so the PDP check uses a product it actually publishes.
    local sfprod; sfprod="$(curl -fsS -b "$sfjar" "$STOREFRONT/" | grep -oE 'href="/products/[^"]+"' | head -1 | sed -E 's#href="/products/([^"]+)"#\1#')"
    check "L14a home renders products" "</h3>" bash -c "curl -fsS -b '$sfjar' $STOREFRONT/"
    check "L14b search renders" "/products/" bash -c "curl -fsS -b '$sfjar' '$STOREFRONT/search'"
    check "L14c product detail renders" "<h1" bash -c "curl -fsS -b '$sfjar' '$STOREFRONT/products/$sfprod'"
  else
    skip "L14a-c storefront SSR — no demo storefront published (needs --data full)"
  fi
  check "L14d account redirects unauth" "307" bash -c "curl -s -o /dev/null -w '%{http_code}' $STOREFRONT/account"

  stage "L15-L19  Money flow: cart → checkout saga → ledger → refund"
  pay_scalar() { docker exec 3commerce-postgres psql -U payments_svc -d payments_db -tAc "$1" 2>/dev/null | tr -d '[:space:]'; }
  # Tables live in each service's named schema (ADR-0022), and the service role's search_path
  # ("$user",public) does not include it — so every direct psql query must schema-qualify.
  local trialbal='SELECT COALESCE(sum("DebitMinor"),0)-COALESCE(sum("CreditMinor"),0) FROM payments."JournalLines"'
  # Shop like a real shopper on the demo store L14 pinned: a product SELLABLE there, taken from the store's
  # own listing (its published catalogue in its currency, the same per-store/per-currency offer gate checkout
  # applies, ADR-0059), added to the cart IN the store's currency and shipped to a country it serves. A
  # product picked blind from Ordering's projection is arbitrary relative to the store, and checkout
  # (correctly) refuses it: wrong currency (checkoutBlock=1) or not sellable there (checkoutBlock=2).
  local prod=""
  if [[ -n "$sfid" && -n "$sfcur" ]]; then
    prod="$(curl -fsS "$GATEWAY/api/catalog/products?storefrontId=$sfid&currency=$sfcur&pageSize=1" 2>/dev/null \
      | python3 -c 'import json, sys; h = json.load(sys.stdin); print(h[0]["id"] if h else "")' 2>/dev/null)"
  fi
  local cartjar=/tmp/3c-e2e-cart.txt; rm -f "$cartjar"
  # Every order must belong to a storefront (checkout now rejects the synthetic default), so the money
  # flow needs a real demo store to attribute to; skip when none is published (import-only stack).
  if [[ -n "$prod" && -n "$sfid" ]]; then
    local addbody=/tmp/3c-e2e-cart-add.json addcode
    addcode="$(curl -s -o "$addbody" -w '%{http_code}' -c "$cartjar" -X POST $GATEWAY/api/ordering/cart/items -H 'content-type: application/json' -d "{\"productId\":\"$prod\",\"quantity\":2,\"currency\":\"$sfcur\"}")"
    [[ "$addcode" == "200" ]] && pass "L15 add to cart ($sfslug store, $sfcur)" || fail "L15 add to cart (HTTP $addcode: $(problem_summary "$addbody"))"

    local shipjson; shipjson="$(python3 -c '
import json, sys
c = sys.argv[1]
city, pc = {"AU": ("Melbourne", "3000"), "DE": ("Berlin", "10115"), "US": ("New York", "10001")}.get(c, ("Capital", "1000"))
print(json.dumps({"name": "E", "line1": "1 St", "city": city, "postcode": pc, "country": c}))' "$sfship")"
    local cobody=/tmp/3c-e2e-checkout.json cocode co cokey
    # One Idempotency-Key per checkout (ADR-0074) — L16b re-sends it.
    cokey="$(python3 -c 'import uuid; print(uuid.uuid4())')"
    cocode="$(curl -s -o "$cobody" -w '%{http_code}' -b "$cartjar" -X POST $GATEWAY/api/ordering/checkout -H 'content-type: application/json' -H "Idempotency-Key: $cokey" -d "{\"email\":\"e2e@example.com\",\"storefrontId\":\"$sfid\",\"shippingAddress\":$shipjson}")"
    co="$(cat "$cobody" 2>/dev/null)"
    local oid gross secret
    oid="$(grep -oE '"orderId":"[^"]+"' <<<"$co" | cut -d'"' -f4)"
    gross="$(grep -oE '"grossMinor":[0-9]+' <<<"$co" | grep -oE '[0-9]+')"
    secret="$(grep -oE '"clientSecret":"pi_fake_[^"]+"' <<<"$co")"
    # A refusal prints its HTTP status + problem+json title/detail/code, so it is diagnosable from the log alone.
    { [[ -n "$oid" && -n "$secret" && "${gross:-0}" -gt 0 ]] && pass "L16 checkout (gross=$gross $sfcur, ship to $sfship, intent returned)"; } \
      || fail "L16 checkout on $sfslug ($sfcur, ship to $sfship) -> HTTP $cocode: $(problem_summary "$cobody")"

    # L16b (ADR-0074): the shopper retries (a timeout, a lost answer, a double click) with the SAME key — the gateway
    # passes the header through and Ordering re-attaches: the same order and intent, marked Idempotent-Replayed, never a
    # second checkout or charge (the cart is already empty, so without the key this would be a 400).
    local rebody=/tmp/3c-e2e-checkout-retry.json rehead=/tmp/3c-e2e-checkout-retry.head recode reoid
    recode="$(curl -s -D "$rehead" -o "$rebody" -w '%{http_code}' -b "$cartjar" -X POST $GATEWAY/api/ordering/checkout -H 'content-type: application/json' -H "Idempotency-Key: $cokey" -d "{\"email\":\"e2e@example.com\",\"storefrontId\":\"$sfid\",\"shippingAddress\":$shipjson}")"
    reoid="$(grep -oE '"orderId":"[^"]+"' "$rebody" 2>/dev/null | cut -d'"' -f4)"
    { [[ "$recode" == 201 && -n "$oid" && "$reoid" == "$oid" ]] && grep -qi '^idempotent-replayed: *true' "$rehead" \
        && pass "L16b checkout retry with the same Idempotency-Key re-attaches (same order $oid, replayed)"; } \
      || fail "L16b checkout retry with the same key -> HTTP $recode, order '${reoid:-none}' (first '${oid:-none}'): $(problem_summary "$rebody")"

    # Wait for the saga to start, then simulate the payment.
    sleep 3
    local intent="pi_fake_$(tr -d - <<<"$oid")"
    curl -s -o /dev/null -X POST "localhost:5104/dev/simulate-payment/$intent"
    local confirmed=0
    for _ in $(seq 1 15); do
      [[ "$(curl -s $GATEWAY/api/ordering/orders/$oid/status | grep -oE '"status":"[^"]+"' | cut -d'"' -f4)" == "Confirmed" ]] && { confirmed=1; break; }; sleep 2
    done
    [[ $confirmed == 1 ]] && pass "L17 saga confirms order" || fail "L17 saga confirm"

    # L17b: OrderConfirmed reached EVERY subscriber — Fulfillment recorded the order (a shipment, or a hold that
    # defers it) AND Notifications emailed the confirmation. Two services whose consumers share a queue name
    # (same consumer class name, ADR-0060) become competing consumers and each order reaches only ONE of them.
    local fulfilled=0 emailed=0
    for _ in $(seq 1 15); do
      [[ $fulfilled == 1 ]] || { [[ "$(curl -s -b "$admin" "$GATEWAY/api/fulfillment/admin/shipments?orderId=$oid")$(curl -s -b "$admin" "$GATEWAY/api/fulfillment/admin/orders/$oid/holds")" == *'"id"'* ]] && fulfilled=1; }
      [[ $emailed == 1 ]] || { grep -aq "Order $oid for" "$ROOT/.run/notifications.log" 2>/dev/null && emailed=1; }
      [[ $fulfilled == 1 && $emailed == 1 ]] && break; sleep 2
    done
    { [[ $fulfilled == 1 && $emailed == 1 ]] && pass "L17b confirmed order reached Fulfillment AND Notifications"; } \
      || fail "L17b OrderConfirmed fan-out (fulfillment=$fulfilled email=$emailed) — a queue shared by two services? ADR-0060"

    local saleTb; saleTb="$(pay_scalar "$trialbal")"
    { [[ "$saleTb" == "0" ]] && pass "L18 ledger balanced after sale"; } || fail "L18 trial balance=$saleTb"

    # Unique key per order — a fixed key would (correctly) dedupe across re-runs on a persistent DB.
    curl -s -o /dev/null -b "$admin" -X POST $GATEWAY/api/payments/admin/refunds -H 'content-type: application/json' -H "Idempotency-Key: e2e-refund-$oid" -d "{\"orderId\":\"$oid\",\"amountMinor\":$gross,\"reason\":\"e2e\"}"
    # Poll for the refund saga (RefundRequested → ExecuteRefundConsumer → Refunds row + reversal): a fixed
    # sleep is too tight on a loaded CI runner, so wait up to ~30s for the row to land instead of racing it.
    local refunded=0 refTb
    for _ in $(seq 1 15); do
      refunded="$(pay_scalar "SELECT count(*) FROM payments.\"Refunds\" WHERE \"OrderId\"='$oid'")"
      [[ "${refunded:-0}" -ge 1 ]] && break; sleep 2
    done
    refTb="$(pay_scalar "$trialbal")"
    { [[ "$refTb" == "0" && "${refunded:-0}" -ge 1 ]] && pass "L19 refund reverses, ledger balanced"; } || fail "L19 refund (tb=$refTb refunds=$refunded)"
  elif [[ -n "$sfid" ]]; then
    fail "L15-L19 demo storefront '$sfslug' lists no sellable product in ${sfcur:-its currency}"
  else
    skip "L15-L19 money flow — no demo storefront to attribute the order (needs --data full)"
  fi

  # L19b: refunds are PDP-enforced (refund_permission_enforcement). The dev admin is a MasterGlobal principal, so
  # its effective permissions include payment.refund — the admin UI enables Refund / Approve from this list, and
  # L19 above refunded through the real gateway → PEP → PDP. (/internal → 404 is the gateway's own L4b.)
  local perms
  perms="$(curl -s -b "$admin" "$GATEWAY/api/identity/me/permissions")"
  { [[ "$perms" == *'"payment.refund"'* ]] && pass "L19b refund permission live: the admin holds payment.refund"; } \
    || fail "L19b refund permission (GET /api/identity/me/permissions lacks payment.refund: ${perms:0:200})"

  # The list reporter's closing tally, e.g. "2 flaky, 4 skipped, 107 passed". Playwright counts a flaky
  # test (failed, then passed on retry) as green, so report it instead of only "N passed".
  pw_tally() {
    local t
    t=$(grep -E '^  [0-9]+ (passed|failed|flaky|skipped|interrupted|did not run)' /tmp/3c-playwright.log \
      | sed -E 's/^ +//; s/ \(.*\)$//' | paste -sd, - | sed 's/,/, /g')
    echo "${t:-no Playwright summary}"
  }
  pw_flaky_names() {
    awk '/^  [0-9]+ flaky/ {f=1; next} f && /^    / {sub(/^ +/, ""); print "    flaky: " $0; next} {f=0}' /tmp/3c-playwright.log
  }
  stage "L20  Storefront + Admin E2E (Playwright, real browser)"
  if [[ -d "$ROOT/src/Storefront/node_modules/@playwright" ]]; then
    wait_http "http://localhost:5200/login" || true  # ensure admin is up
    wait_http "http://localhost:5300/login" || true  # ensure supplier portal is up
    if ( cd "$ROOT/src/Storefront" && STOREFRONT_URL="$STOREFRONT" ADMIN_URL="http://localhost:5200" SUPPLIER_URL="http://localhost:5300" GATEWAY_URL="$GATEWAY" pnpm exec playwright test >/tmp/3c-playwright.log 2>&1 ); then
      pass "L20 storefront + admin E2E ($(pw_tally))"
      # CI retries (playwright.config.ts) let a starved test pass on its 2nd try: name every flaky one.
      pw_flaky_names
    else
      fail "L20 E2E ($(pw_tally))"; grep -E 'passed|failed|✘|›' /tmp/3c-playwright.log | tail -8
      # .run/ in both modes: a reused stack's frontends were started by dev-up.sh, which logs there too.
      echo "--- admin log ---"; tail -25 "$ROOT/.run/admin.log" 2>/dev/null
      echo "--- storefront log ---"; tail -10 "$ROOT/.run/storefront.log" 2>/dev/null
    fi
  else
    echo "  (skipped: Playwright not installed — cd src/Storefront && pnpm install --frozen-lockfile && pnpm exec playwright install chromium)"
  fi

  stage "L20b Telemetry in Loki + Tempo + Mimir — gateway + security logs, DB spans, Admin traces, MassTransit + runtime metrics"
  if curl -fsS -m 3 -o /dev/null http://localhost:3100/ready && curl -fsS -m 3 -o /dev/null http://localhost:3200/ready; then
    local tel_start tel_end; tel_end="$(date +%s)"; tel_start=$(( tel_end - 3600 ))
    # Batched exporters flush every few seconds: poll each signal for up to 60 s before calling it missing.
    tel_loki() {
      curl -fsS -m 5 -G http://localhost:3100/loki/api/v1/query_range --data-urlencode "query=$1" \
        --data-urlencode "start=${tel_start}000000000" --data-urlencode "end=$(date +%s)000000000" --data-urlencode limit=1 2>/dev/null \
        | grep -q '"values":\[\['
    }
    tel_tempo() {
      curl -fsS -m 5 -G http://localhost:3200/api/search --data-urlencode "q=$1" --data-urlencode limit=1 \
        --data-urlencode "start=$tel_start" --data-urlencode "end=$(( $(date +%s) + 60 ))" 2>/dev/null \
        | grep -q '"traceID"'
    }
    tel_poll() { local i; for i in $(seq 1 12); do "$@" && return 0; sleep 5; done; return 1; }
    tel_mimir() {
      curl -fsS -m 5 -G http://localhost:9009/prometheus/api/v1/query --data-urlencode "query=$1" 2>/dev/null \
        | grep -q '"result":\[{'
    }
    if tel_poll tel_loki '{service_name="gateway"}'; then pass "L20b gateway logs in Loki"; else fail "L20b gateway logs in Loki"; fi
    # A login for an account that does not exist: a side-effect-free security event (no counter, no lockout).
    curl -s -m 10 -o /dev/null -X POST "$GATEWAY/api/identity/login" -H 'content-type: application/json' \
      -d "{\"email\":\"l20b-nobody-$(date +%s)@example.com\",\"password\":\"not-a-real-password\"}" || true
    if tel_poll tel_loki '{log_category="security"} |= "Security: "'; then pass "L20b security logs in Loki (log_category=security)"; else fail "L20b security logs in Loki"; fi
    if tel_poll tel_mimir 'sum(messaging_masstransit_consume_ea_total)'; then pass "L20b MassTransit metrics in Mimir"; else fail "L20b MassTransit metrics in Mimir"; fi
    if tel_poll tel_mimir 'sum(dotnet_gc_collections_total)'; then pass "L20b .NET runtime metrics in Mimir"; else fail "L20b .NET runtime metrics in Mimir"; fi
    if tel_poll tel_tempo '{span.db.system.name="postgresql"}'; then pass "L20b DB (Npgsql) spans in Tempo"; else fail "L20b DB spans in Tempo"; fi
    if tel_poll tel_tempo '{resource.service.name="admin"}'; then pass "L20b Admin traces in Tempo"; else fail "L20b Admin traces in Tempo"; fi
  else
    echo "  (skipped: Loki/Tempo not running — the LGTM services are part of the full infra set only)"
  fi

  stage "L20c Error inbox (GlitchTip, ADR-0067) — a .NET 500 and the storefront's error probes become issues with release + trace id"
  if curl -fsS -m 3 -o /dev/null http://localhost:8000/_health/; then
    # gt_json <api path> <python expr over `d`>: prints the expression's value ('' on any failure).
    gt_json() {
      glitchtip_api "$1" 2>/dev/null | python3 -c "import json,sys
try:
    d = json.load(sys.stdin); v = $2
    print(v if v is not None else '')
except Exception:
    print('')" 2>/dev/null
    }
    # .NET: the catalog service's internal error probe (gateway-unreachable; not mapped in Production). Its 500
    # problem+json names the request's W3C trace id; the inbox must hold an issue carrying that trace id, and the
    # latest event of it must carry catalog's release (the "Release identity:" line L2b checked).
    local probe gt_trace gt_issue gt_release gt_want i
    probe="$(curl -s -m 10 http://localhost:5102/health/error-probe 2>/dev/null)"
    gt_trace="$(grep -oE '"traceId":"00-[0-9a-f]{32}' <<<"$probe" | cut -d- -f2)"
    gt_want="$(grep -a -m1 'Release identity:' "$ROOT/.run/catalog.log" 2>/dev/null | grep -oE 'service\.version=[^ ]+' | cut -d= -f2)"
    gt_issue=""
    if [[ -n "$gt_trace" ]]; then
      for i in $(seq 1 20); do
        gt_issue="$(gt_json "projects/3commerce/backend/issues/?query=trace_id:$gt_trace" "d[0]['id'] if d else None")"
        [[ -n "$gt_issue" ]] && break; sleep 3
      done
    fi
    if [[ -z "$gt_trace" ]]; then
      fail "L20c .NET error probe (no 500 problem+json with a traceId from catalog /health/error-probe: ${probe:0:160})"
    elif [[ -z "$gt_issue" ]]; then
      fail "L20c .NET error → GlitchTip (no backend issue with trace_id $gt_trace after 60 s)"
    else
      gt_release="$(gt_json "issues/$gt_issue/events/latest/" "next((t['value'] for t in d.get('tags', []) if t['key'] == 'release'), None)")"
      if [[ -n "$gt_want" && "$gt_release" == "$gt_want" ]]; then
        pass "L20c .NET error → GlitchTip issue $gt_issue (trace_id $gt_trace, release $gt_release)"
      else
        fail "L20c .NET error release (issue $gt_issue carries '${gt_release:-none}', catalog runs '${gt_want:-?}')"
      fi
    fi
    # Storefront SSR: L20's observability spec hit /probe/error (→ onRequestError → inbox): a runtime:node issue must
    # have been SEEN during this run, with a trace id and a release.
    local gt_seen gt_sf_trace gt_sf_want gt_sf_issue gt_sf_release
    gt_seen=""
    for i in $(seq 1 20); do
      gt_seen="$(gt_json "projects/3commerce/storefront/issues/?query=runtime:node" \
        "next((i['id'] for i in d if i['lastSeen'] >= '$LIVE_START_ISO'), None)")"
      [[ -n "$gt_seen" ]] && break; sleep 3
    done
    if [[ -z "$gt_seen" ]]; then
      if [[ -f "$ROOT/src/Storefront/node_modules/.bin/playwright" ]]; then
        fail "L20c storefront SSR error → GlitchTip (no runtime:node issue seen during this run)"
      else
        echo "  (skipped: storefront SSR error — Playwright not installed, L20 did not run /probe/error)"
      fi
    elif [[ -n "$(gt_json "issues/$gt_seen/events/latest/" "d['contexts']['trace']['trace_id'] if d.get('contexts', {}).get('trace', {}).get('trace_id') and any(t['key'] == 'release' and t['value'] not in ('', '0.0.0') for t in d.get('tags', [])) else None")" ]]; then
      pass "L20c storefront SSR error → GlitchTip issue $gt_seen (trace id + release)"
    else
      fail "L20c storefront SSR error (issue $gt_seen lacks a trace id or a release)"
    fi
    # Storefront browser: L20's spec intercepts /rum in the page (it asserts the payload), so the relay hop is proven
    # here: a Faro-shaped batch with one exception and a fresh trace id, posted same-origin to /rum like the browser
    # does, must become a runtime:browser issue carrying that trace id and the storefront's release.
    gt_sf_trace="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
    gt_sf_want="$(grep -a -m1 'Release identity:' "$ROOT/.run/storefront.log" 2>/dev/null | grep -oE 'service\.version=[^ ]+' | cut -d= -f2)"
    curl -s -m 10 -o /dev/null -X POST "http://localhost:3000/rum" -H 'content-type: application/json' -H 'sec-fetch-site: same-origin' \
      -d "{\"meta\":{\"app\":{\"name\":\"storefront\",\"version\":\"${gt_sf_want:-0.0.0}\",\"environment\":\"dev\"},\"page\":{\"url\":\"http://localhost:3000/probe/client-error?x=1\"}},\"exceptions\":[{\"type\":\"Error\",\"value\":\"L20c relay probe\",\"timestamp\":\"$(date -u '+%Y-%m-%dT%H:%M:%S.000Z')\",\"stacktrace\":{\"frames\":[{\"filename\":\"http://localhost:3000/_next/static/chunks/app/probe/client-error/page.js\",\"function\":\"ClientErrorProbe\",\"lineno\":1,\"colno\":1}]},\"trace\":{\"trace_id\":\"$gt_sf_trace\",\"span_id\":\"${gt_sf_trace:0:16}\"}}]}" || true
    gt_sf_issue=""
    for i in $(seq 1 20); do
      gt_sf_issue="$(gt_json "projects/3commerce/storefront/issues/?query=trace_id:$gt_sf_trace" "d[0]['id'] if d else None")"
      [[ -n "$gt_sf_issue" ]] && break; sleep 3
    done
    if [[ -z "$gt_sf_issue" ]]; then
      fail "L20c storefront browser error via /rum → GlitchTip (no storefront issue with trace_id $gt_sf_trace after 60 s)"
    else
      gt_sf_release="$(gt_json "issues/$gt_sf_issue/events/latest/" "next((t['value'] for t in d.get('tags', []) if t['key'] == 'release'), None)")"
      if [[ -n "$gt_sf_want" && "$gt_sf_release" == "$gt_sf_want" ]]; then
        pass "L20c storefront browser error via /rum → GlitchTip issue $gt_sf_issue (trace_id $gt_sf_trace, release $gt_sf_release)"
      else
        fail "L20c storefront browser error release (issue $gt_sf_issue carries '${gt_sf_release:-none}', storefront runs '${gt_sf_want:-?}')"
      fi
    fi
  else
    echo "  (skipped: GlitchTip not running — it is part of the full infra set only)"
  fi

  stage "L20d Continuous profiling (Pyroscope, ADR-0068) — ingest → query round trip + Grafana's Pyroscope datasource and Tempo → profile link"
  if curl -fsS -m 3 -o /dev/null http://localhost:4040/ready; then
    # Round trip that holds on every platform: push a small CPU profile (folded stacks) under a unique service name,
    # then find that service and its frames through the query API Grafana uses. (A v2 store makes data queryable
    # after its segment flush — tens of seconds — hence the poll.)
    local py_now py_svc py_names py_flame py_ds py_t2p py_dotnet i
    py_now="$(date +%s)"; py_svc="e2e-l20d-$py_now"
    printf 'main;handleRequest;l20dWork 100\nmain;handleRequest;l20dDb 50\n' | curl -s -m 10 -o /dev/null -X POST --data-binary @- \
      "http://localhost:4040/ingest?name=${py_svc}.cpu%7Bdeployment_environment_name%3Dci%7D&from=$((py_now - 10))&until=${py_now}&format=folded&spyName=e2e&sampleRate=100&units=samples&aggregationType=sum" || true
    py_names=""
    for i in $(seq 1 30); do
      py_names="$(curl -s -m 5 -X POST -H 'content-type: application/json' \
        -d "{\"name\":\"service_name\",\"start\":$(( (py_now - 3600) * 1000 )),\"end\":$(( ($(date +%s) + 60) * 1000 ))}" \
        http://localhost:4040/querier.v1.QuerierService/LabelValues 2>/dev/null)"
      [[ "$py_names" == *"\"$py_svc\""* ]] && break; sleep 3
    done
    py_flame="$(curl -s -m 10 -X POST -H 'content-type: application/json' \
      -d "{\"profileTypeID\":\"process_cpu:cpu:nanoseconds:cpu:nanoseconds\",\"labelSelector\":\"{service_name=\\\"$py_svc\\\"}\",\"start\":$(( (py_now - 3600) * 1000 )),\"end\":$(( ($(date +%s) + 60) * 1000 ))}" \
      http://localhost:4040/querier.v1.QuerierService/SelectMergeStacktraces 2>/dev/null)"
    if [[ "$py_names" == *"\"$py_svc\""* && "$py_flame" == *'"l20dWork"'* && "$py_flame" == *'"l20dDb"'* ]]; then
      pass "L20d Pyroscope ingest → query round trip ($py_svc: pushed frames found in the merged CPU flamegraph)"
    else
      fail "L20d Pyroscope round trip ($py_svc — services: ${py_names:0:120}; flamegraph: ${py_flame:0:120})"
    fi
    # .NET application profiles exist only where the native profiler is loaded: Linux containers with the profiling env
    # (Helm profiling.enabled, deploy/.env.dev). Bare-run processes never load it (and on macOS it does not exist).
    py_dotnet="$(grep -oE '"(identity|catalog|entity|ordering|payments|fulfillment|support|marketing|pricing|audit|workflow|entitlement|usage|notifications|gateway|admin|supplier-portal)"' <<<"$py_names" | tr -d '"' | tr '\n' ' ')"
    if [[ -n "$py_dotnet" ]]; then
      pass "L20d .NET services sending profiles: $py_dotnet"
    else
      echo "  (skipped: no .NET service profiles — this stack runs the services bare on $(uname -s), where the Pyroscope .NET profiler is not loaded; it is Linux-only and enabled in containers/Kubernetes by the profiling env)"
    fi
    py_ds="$(curl -fs -m 5 -u "admin:${GRAFANA_ADMIN_PASSWORD:-admin}" http://localhost:3001/api/datasources/uid/pyroscope 2>/dev/null)"
    py_t2p="$(curl -fs -m 5 -u "admin:${GRAFANA_ADMIN_PASSWORD:-admin}" http://localhost:3001/api/datasources/uid/tempo 2>/dev/null)"
    if [[ "$py_ds" == *'"type":"grafana-pyroscope-datasource"'* && "$py_t2p" == *'"tracesToProfiles":{'*'"datasourceUid":"pyroscope"'* ]]; then
      pass "L20d Grafana: Pyroscope datasource + Tempo traces-to-profiles link provisioned"
    else
      fail "L20d Grafana Pyroscope datasource / Tempo tracesToProfiles missing"
    fi
  else
    echo "  (skipped: Pyroscope not running — it is part of the full infra set only)"
  fi

  stage "L20e Alert rules (ADR-0089) — provisioned = rules.yml, no evaluation error, every query runs, source metrics present"
  local ar_out ar_rc
  # --wait: on a fresh stack the ledger trial balance first runs at the next 5-minute mark.
  ar_out="$("$ROOT/scripts/check-alert-rules.sh" --wait 420 2>&1)"; ar_rc=$?
  if (( ar_rc == 2 )); then
    echo "  (skipped: Grafana/Mimir not running — they are part of the full infra set only)"
  elif (( ar_rc == 0 )); then
    pass "L20e $(tail -1 <<<"$ar_out")"
  else
    fail "L20e alert rules"; grep -E 'FAIL' <<<"$ar_out" | head -10
  fi

  live_teardown
  trap - INT TERM
}

# ── Run ──────────────────────────────────────────────────────────────────────
printf '\033[1m3commerce E2E verification — mode: %s\033[0m\n' "$MODE"
[[ "$MODE" != "live" ]] && run_automated
[[ "$MODE" == *live* ]] && run_live

stage "Summary"
printf '  passed: %d   failed: %d\n' "$PASS" "$FAIL"
if (( FAIL > 0 )); then
  printf '\n  failing checks:\n'; printf '    - %s\n' "${FAILED[@]}"
  exit 1
fi
printf '\n  \033[32mAll checks passed.\033[0m\n'
