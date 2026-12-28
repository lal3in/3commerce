# Engineering gotchas

Failure modes that have each cost this project at least one red CI run, a flaky suite, or a
wrong number in the ledger. Each entry: the rule, then why. Read the section that matches what
you are touching before you push.

---

## Formatting and restore (CI `build-test`)

- **Format-verify every project a change touches, Domain included.** `build-test` runs
  `dotnet format --verify-no-changes` with analyzers, so style diagnostics fail the build even
  though `dotnet build`/`dotnet test` pass locally. `IDE0040` (explicit accessibility) applies to
  interface members too — write `public Task<…>` like `IPaymentProvider`. PR #202 failed on a new
  `IDirectDebitProvider` in a `*.Domain` project nobody format-checked. The repo's pre-push hook
  (`.githooks/pre-push`) runs this check for you.
- **After `dotnet ef migrations add`, run `dotnet format` on the Infrastructure csproj that holds
  the migration** (e.g. `dotnet format src/Services/Ordering/Infrastructure/3commerce.Ordering.Infrastructure.csproj`).
  The scaffolder emits block-scoped namespaces and a charset `.editorconfig` rejects
  (`IDE0161`, `CHARSET`); formatting the Api project misses it. Bit PRs #40 and #48.
- **A new NuGet advisory on a transitive package fails restore on every PR** (`NU1903`, CI restores
  warnings-as-errors with audit on) — not caused by the PR. Under central package management a bare
  `<PackageVersion>` only binds direct references, so pin BOTH: the `<PackageVersion>` in
  `Directory.Packages.props` (comment the GHSA id) **and** a version-less `<PackageReference>` in the
  project that pulls it in. Precedents: `Microsoft.OpenApi` (every `*.Api` csproj), `SSH.NET`
  (`tests/3commerce.IntegrationTests`). Verify with `dotnet restore <proj> --force-evaluate`; for
  test-infra packages also run one integration test.
- **A patch bump can re-open a pinned advisory one hop away (audit E17).** Microsoft.AspNetCore.Authentication.JwtBearer
  10.0.16 still resolves Microsoft.IdentityModel 8.19.2 -> `Microsoft.Bcl.Cryptography` 10.0.2 (GHSA-jhxf-6qff-p2jg), so
  every project that only had JwtBearer through `BuildingBlocks.Infrastructure` failed restore with `NU1903` — the pin
  now lives in that csproj too. After a NuGet sweep, restore the whole sln before anything else, and run
  `dotnet list 3commerce.sln package --vulnerable --include-transitive`. Before a major or minor of a framework-adjacent
  package, read its net10.0 dependency group on nuget.org: OpenTelemetry 1.21+ pulls `System.Diagnostics.DiagnosticSource`
  11.0.0 (a .NET 11-line package), which is why it is held at 1.20.x (ADR-0107).
- **Every `apt-get update` in a Dockerfile retries (the profiler stage, ADR-0068).** compose-smoke (`launch.sh --fresh`) builds every image at
  once — the 17 .NET service/portal images carry the profiler stage — so one moment of Ubuntu mirror inconsistency (`Hash Sum mismatch` on `archive.ubuntu.com`) failed the
  whole job on `test` (2026-11-26) although the same build was green on develop minutes earlier. The stage now loops
  `apt-get -o Acquire::Retries=5 update` up to 5 times; keep any new `apt-get` in an image build on the same pattern.
- **The storefront is pnpm-only, at the `packageManager` pin (ADR-0070).** `src/Storefront/pnpm-lock.yaml` is
  the lock; CI (`pnpm/action-setup` reads the pin), the Dockerfile (installs exactly the pinned version) and
  `browser-e2e`/`docker`/`kind-deploy` all run `pnpm install --frozen-lockfile`, so a lock that is out of step
  with `package.json` fails all three together (the npm-era version of this was #346). After changing a
  dependency run `pnpm install` (or `pnpm add <pkg>`) with the pinned pnpm and commit `pnpm-lock.yaml`; never
  run `npm install` there (it writes a `package-lock.json` nothing reads and an npm-shaped `node_modules`).
  Settings live in `src/Storefront/pnpm-workspace.yaml`, NOT a `"pnpm"` field in `package.json` (pnpm 10+
  ignores that field silently): `overrides`, and `allowBuilds` — a new dependency with an install script fails
  the install with `ERR_PNPM_IGNORED_BUILDS` until it is listed there (`false` when a prebuilt binary ships as
  an optional dependency, `true` only when the script is genuinely needed). pnpm's node_modules is strict: code
  can import only DIRECT dependencies — a transitive package (e.g. `playwright` under `@playwright/test`) is
  `MODULE_NOT_FOUND`; depend on it explicitly or import the package that re-exports it.
  The storefront lints with the ESLint CLI over `eslint.config.mjs` (flat config): Next 16 removed `next lint`, and a
  `next build` rewrites `tsconfig.json` (`jsx`, `.next/dev/types`) — commit what it writes. A caret range can quietly
  add a SECOND copy of a global singleton such as `@opentelemetry/api` when a newer minor lands (`pnpm peers check`
  shows it); the override in `pnpm-workspace.yaml` keeps one (ADR-0107).
  `scripts/dev-up.sh` and `scripts/e2e-verify.sh` (A7) both self-heal missing/npm-installed `node_modules` through
  `require_storefront_deps` (`scripts/lib/preflight.sh`); it `exit 1`s, so call it in a subshell where a failure must be recorded, not abort.

## Integration tests (Testcontainers)

- **A test client of a synchronous long endpoint needs that endpoint's budget, not HttpClient's 100 s (audit E18).** The
  catalog sample import runs inside the request; the gateway gives that one route 5 minutes (`catalog-import` cluster).
  `CatalogSearchTests` imported with a default client: ~22 s alone, but 2 min on a loaded machine and over 100 s in a
  verbose full lane, so the client cancelled it and the class failed in setup. Give the client the route's budget
  (`ImportBudget`), never a retry.
- **`Include(p => p.Children)` without an `OrderBy` returns the children in no particular order (audit E18).** Postgres
  reads them in heap order, which changes when a row is updated. `SampleDataImporter` priced variants by their list
  position, so a re-import swapped the prices of a multi-variant product and re-announced ~1 in 3 products every time
  (and the owner's dev DB had 2865 of 4853 multi-variant products mispriced). Match children by a key (the SKU), and
  order the include (`Include(p => p.Variants.OrderBy(v => v.Sku))`) where the order is shown or published.
- **A test client keeps a minted internal-claims token at its peril: it expires in 5 minutes (audit E15).** The gateway
  mints one per request; a test that sets `DefaultRequestHeaders` once and then runs 20 rounds or long waits gets `401`
  in the loaded full lane and never alone (`ReadinessOutboxOrderingTests`, `CheckoutOfferGateParityTests`). Use
  `FreshClaimsClient.Create(host, () => fixture.MintInternalClaims(...))` — it mints per request.
- **A test that queues a backlog must wait in proportion to it (audit E15).** `Eventually.PollAsync`'s 30 s fits ONE
  projection; `ReadinessOutboxOrderingTests` queues 640 events, which drain in 15 s alone and well over 30 s in the full
  lane — the last storefronts showed "no row; deliveries: none", still queued, not lost. Use
  `Eventually.WhileProgressingAsync(condition, progress)`: it waits while progress (messages consumed) keeps moving and
  fails only on a stall.
- **Events applied on separate partitions land in either order: wait for every one you assert (audit E15).** The FR-7
  sweep publishes one `GuestOrderOwnerVerified` per order; waiting for the first order and asserting the second raced.

- **Cap every `WebApplicationFactory`'s Npgsql pool and raise the container's ceiling.** Fixtures
  start many factories (Phase4Fixture: 7 per test), each with a default 100-connection pool, against
  one Postgres. Under CI load a random test 500s with `53300: sorry, too many clients already` — it
  looks like a bug in whichever test lost the draw; don't chase it. Use
  `new NpgsqlConnectionStringBuilder(cs) { MaxPoolSize = 10, MinPoolSize = 0 }` and
  `.WithCommand("-c", "max_connections=400")` on every shared fixture and per-class container (PR #155).
- **To drive a consumer, publish via `IBus`, not a scoped `IPublishEndpoint`.** Services use the EF
  transactional outbox: a scoped publish only leaves when a `SaveChanges` flushes it, and a test has
  none, so the consumer never runs and the test times out. Use
  `fixture.<Service>.Services.GetRequiredService<IBus>().Publish(msg)`, then poll the target DB
  (see `UsageChargeRevenueTests`, `DigitalFulfilmentTests.PollAsync`).
- **A test-built host must wait for its bus to start, because both publishing and stopping depend on it.**
  MassTransit's hosted service `StartAsync` returns at once and starts the bus in the background
  unless `MassTransitHostOptions.WaitUntilStarted` is set. `AddServiceBus` now sets it (with a bounded
  `StartTimeout`) for every service, so every fixture host and any ad-hoc host built on `AddServiceBus`
  waits; `TestBusHosting.WaitForBusStartup()` (PR #284/#285) was folded into it. A host that builds its bus
  any other way must set the option itself (`Bus.Factory…StartAsync()` already waits). Without it, two
  failures look like slow tests, and raising the timeout fixes neither:
  1. *Lost message.* A publish that reaches RabbitMQ before the queue is bound is silently dropped
     (`MockEmailCaptureTests` failed this way at 30 s and at 120 s, PR #284).
  2. *Zombie consumer.* A `WebApplicationFactory` disposed before its start finishes (a ~100 ms test,
     or create-then-dispose to declare a queue) is never stopped. `MassTransitBus.StopAsync` logs
     `Failed to stop bus … (Not Started)` and does nothing. The bus then finishes starting with an
     already-disposed `IServiceProvider` and keeps competing for its service's durable queues on the
     shared broker. Every message it takes faults (`ObjectDisposedException … 'IServiceProvider'`)
     into `_error`, so a *later* test's projection never lands (`StorefrontGoLiveReadinessTests`,
     PR #285). To check a test log, grep for `Failed to stop bus`.

  A host a test creates and never disposes does the same harm without any race: its bus keeps
  consuming from the shared broker's durable queues for the rest of the run (`CatalogOfferDuplicateGuardTests`
  and `CatalogOfferPublishTests` leaked 4 Catalog hosts, and `Phase4Fixture` never disposed its Marketing
  host). Dispose every factory a test creates (`await using`, or the test class's
  `IAsyncLifetime.DisposeAsync`). Every fixture's `CreateFactory` registers its host with a
  `TestHostTracker` (`TestBusHosting.cs`), whose bus observer counts the bus's starts and stops. At
  teardown the fixture disposes any host whose bus is still running and then fails with
  `[Test Collection Cleanup Failure (<collection>)]`, naming the service and the test that created the host. The summary
  still reads `Failed: 0`, but `dotnet test` exits 1 (`e2e-verify.sh` A4–A6 checks for the line). To see
  the names, rerun with `--logger "console;verbosity=detailed"`. That verbosity also prints the app logs:
  expect 0 `Failed to stop bus` and 0 `Cannot access a disposed object`. Compare `Bus started` with
  `Bus stopped` per broker port, but trust the tracker over that log count. MassTransit logs through an
  `AsyncLocal` LogContext, and the stop runs on whichever thread calls `Host.StopAsync` first. When that is
  a test thread that also built an ad-hoc `Bus.Factory` bus (`SpineTests.Duplicate_delivery_…`,
  `CatalogOfferPublishTests`), the line goes to a context with no logger and is lost. So a run can read
  68/67 on one port even though the tracker saw the bus stop (PR #286).
  3. *Disposed while stopping.* A disposed factory is not always a stopped bus. Under
     `WebApplicationFactory`, a minimal-hosting app's `Host.StopAsync` runs twice at once: once from the
     factory's dispose and once from the app's own `app.Run()`, which wakes on ApplicationStopping.
     `MassTransitHostedService.StopAsync` sets its stopped flag *before* it awaits the bus, so the second
     caller returns immediately. If that caller is the factory, it disposes the `IServiceProvider` while
     a busy bus is still draining. The bus never finishes stopping and keeps consuming, and every message it
     takes faults with `ObjectDisposedException 'IServiceProvider'`. Because this only happens when the bus
     is busy, it fails at random. The tracker caught it in `SpineTests` (the restarted Ordering) and in
     Phase3's lazy Catalog host. `AddTestBusHosting` registers `BusStopsBeforeHostDisposal`, which the host
     stops first: it stops MassTransit once, and both callers wait for that stop.
- **A Mac that sleeps mid-run fails whichever test is waiting, and the log looks like a lost message.** Agents
  run suites while the display is off. The Mac then runs in dark-wake windows and goes back to sleep at the end
  of one (`pmset -g log | grep -E 'Sleep|DarkWake'`), pausing the test process, the Docker VM and the broker. A
  wait loop on `DateTimeOffset.UtcNow` finds its deadline gone on wake and throws without looking again:
  `CheckoutOfferGateParityTests` failed with "Ordering approval … did not project", the test timed at `[1 s]`
  (xUnit's Stopwatch stops during sleep) and the run took 9m25s instead of ~4m (5 m asleep, 2026-10-15). Tell a
  sleep from a real timeout by that pair: a short test duration with a 30 s wait, and a long run.
  `scripts/e2e-verify.sh` re-runs itself under `caffeinate -is` on macOS; wrap ad-hoc long runs the same way
  (`caffeinate -is dotnet test …`). Write new waits with `Eventually.PollAsync` / `UntilAsync`
  (`tests/3commerce.IntegrationTests/Eventually.cs`): its budget is Stopwatch time, which pauses while the host
  sleeps, and it polls once more after the budget.
- **A host port a test picks for a container must come from below every ephemeral range, not from port 0.**
  Prefer Testcontainers' random binding (`GetMappedPublicPort`), which Docker allocates itself. When the port
  has to be known before the container exists (`BusStartupIntegrationTests` points a host at a broker that is
  not up yet), a `TcpListener(…, 0)` pick only proves the port is free on the Mac. Docker binds it later inside
  the colima VM, whose Linux ephemeral range (32768–60999) overlaps macOS's (49152–65535). Every connection the
  suite makes to a container is relayed inside the VM (lima port forwarder, then docker-proxy) from a random VM
  ephemeral port, which then sits in TIME_WAIT. Late in a full run, a port that is free on the Mac can therefore
  be held in the VM, and the container start fails with "address already in use". The test passed when run alone
  and failed once at #105 of 400, with only its `[FAIL]` line captured (2026-10-18). Pick from 20000–32767 and
  check it on the loopback (`UnusedPortBelowEphemeralRanges`). To tell this from a lost message: the test fails
  seconds after it starts, not after its 110 s/20 s waits. `e2e-verify.sh` A4–A6 now prints each failed test's
  message and first stack frames, and keeps the whole run in `.run/e2e-integration.log`.
- **Superuser-connected tests do not exercise RLS.** See the FORCE RLS note in `AGENTS.md`.
- **Postgres keeps microseconds; a .NET `DateTimeOffset` keeps 100 ns ticks — and only Linux clocks fill the last
  digit.** `timestamptz` has microsecond resolution and Npgsql drops the seventh fractional digit on write. The macOS
  clock reports whole microseconds, so a time from `TimeProvider.System` round-trips unchanged on a Mac; the Linux
  clock reports 100 ns ticks, so ~9 in 10 values come back different. A test comparing an in-memory time with the
  same time reloaded (`…54.1755249` vs `…54.1755240`) therefore passes locally and fails on CI
  (`SubscriptionRenewalDunningTests`, PR #311 → fix PR below). It is not only a test problem: anything derived from
  the time — a key `renew-{id}-{periodEnd:O}`, a hash over `OccurredAt.ToString("O")` — differs between the aggregate
  that set it and the row reloaded. Truncate at the domain boundary where such a time is SET
  (`Payments.Domain.StoredTime.Of`, used by `Subscription`), so memory and DB hold the same value. **The rule applies
  to every service whose times reach a hash, an idempotency key, or an event the ADR-0060 backfill rebuilds from the
  row** — each keeps its own `StoredTime` (shared code is plumbing only). It bit again in Ordering: P5's
  `OrderConfirmed.CapturedAt = order.CreatedAt` was published at `…02.5351758` but rebuilt by the backfill at
  `…02.535175` (`OrderConfirmedBackfillTests`, PR #322 CI) — fixed by `Ordering.Domain.StoredTime.Of` in
  `CheckoutAttempt.ToOrder` and checkout's attempt creation (`OrderStoredTimeTests`). To reproduce on a
  Mac, pin the clock to a sub-microsecond tick (a fixed `TimeProvider` at `….1755249`), never rely on the system
  clock; EF InMemory/SQLite tests cannot catch it at all. The audit chain is the same pattern: `AuditChain.Append`
  stamps `OccurredAt` with `AuditEntry.StoredPrecision` before hashing. Rows hashed over a 100 ns time before that fix
  are re-verified from stored + 1..9 ticks (ADR-0029 amendment 2026-11-04). That works only because Npgsql truncates.
  A rounding store would need a wider window, and the wider window would admit a 1 µs shift.
  `AuditChainPostgresTests` pins the truncation.
- **Every admin route acts for the caller's tenant now, and `admin` is NOT platform staff (ADR-0093).** Ordering, Catalog,
  Identity RBAC, Support RMAs and the `BindAdminTenant()` groups (Fulfillment, Marketing, Pricing, Usage, Entitlement,
  Audit, Entity) refuse a named foreign `tenantId` (403 `tenant_forbidden`) and 404 another tenant's row by id. Only the
  `platform_admin` claim (minted from `Principal.IsPlatformAdmin`) or `master` crosses tenants — so a test that seeds
  data under a random tenant and calls admin routes with the default fixture operator must mint
  `MintInternalClaims(…, platformAdmin: true)` (Phase3/Phase4) or an operator of that tenant. The RBAC endpoints also ask
  the PDP (`rbac.role.view/manage`): a random `sub` is `403 permission_denied` — seed one with
  `PdpTestSupport.SeedStaffUserAsync`. `BindAdminTenant()` REWRITES a missing `tenantId` argument / body `TenantId` to
  the caller's own tenant before the handler runs (endpoint-filter `Arguments[i] =`), so a handler's
  `?? DefaultTenantId(config)` fallback is dead code behind it; by-id lookups still need an explicit `AdminTenant.Owns`.
- **Payments admin tests act as THEIR tenant (ADR-0091).** The Payments admin routes take the tenant from the `tenant`
  claim, and a named `tenantId` is honoured only under `CanActForTenant`. Every fixture's `MintInternalClaims` defaults
  the claim to the seeded default tenant `…0001`. A test that isolates itself with `tenantId = Guid.NewGuid()` therefore
  gets `403 tenant_forbidden` (create/list) or `404` (by id) unless it mints its operator with
  `tenantId: tenant.ToString()`. `POST /admin/refunds` with an order or charge that has no payment is a `404`, so seed
  one (`Phase4Fixture.SeedSucceededPaymentAsync` / `SeedChargePaymentAsync`, default tenant). A `new Payment { … }`
  without `TenantId` lands under `Guid.Empty`, which no caller can reach. And an approval by the same client that
  created a payout bank account is refused (four-eyes), so approve with a second minted operator.

## Messaging / consumers

- **Never read a MassTransit test harness list synchronously (audit E18).** `harness.Consumed.Select<T>()` (and
  `Published`/`Sent`) is a blocking enumerator: it holds the list's lock while it waits for more messages, until the
  harness goes inactive. When the inactivity cancel fires just as the enumerator finishes, the enumerator (still holding
  the lock) waits for the cancel callback, and the callback waits for the lock. A Workflow unit test hung the unit lane
  for 20 minutes (proved with `dotnet-stack report`). Use the async API: `await harness.Consumed.SelectAsync<T>(f).Count()`
  / `.First()` / `.ToListAsync()`, or `await harness.Consumed.Any<T>(f)`. `scripts/check-test-hygiene.sh` fails a
  synchronous `.Select<T>(` on a harness list.

- **A service starts serving only once its bus is up — and a broker that stays unreachable crashes it.**
  `AddServiceBus` sets `MassTransitHostOptions.WaitUntilStarted` (both overloads), so `Host.StartAsync`
  waits until every receive endpoint's queue is declared, bound and consuming. Kestrel starts after every
  other hosted service (`WebApplicationBuilder` registers it last), so until then the port does not even
  accept connections: `doctor.sh` shows `000`, not `503`. Before, the bus started in the background: a
  service answered requests and published (outbox) before its own queues existed, and on a FRESH broker
  RabbitMQ drops a message published to an exchange with no queue bound yet (first deploy, a wiped broker).
  The start is bounded by `Messaging:StartTimeoutSeconds` (default 120, env `Messaging__StartTimeoutSeconds`):
  MassTransit retries the connection until then, and then the start throws `RabbitMqConnectionException:
  Broker unreachable` and the process exits non-zero. Compose (`restart: unless-stopped`) and Kubernetes
  restart it; bare-run does not, but `dev-up.sh` starts no service before RabbitMQ is healthy. A bare-run
  service that is down with `Broker unreachable` in `.run/<svc>.log` just needs RabbitMQ up and a restart.
  `BusStartupTests` pins the wait, the bound and the slow-broker case.

- **A consumer's class name IS its queue name — and the broker is shared, so it must be unique across
  services (ADR-0060).** Every bus uses `MassTransitExtensions.EndpointNameFormatter` (kebab-case, no
  prefix, one vhost), so `OrderConfirmedConsumer` → queue `order-confirmed` in whichever service declares
  it. Fulfillment and Notifications both did: they became COMPETING consumers of one queue, so each
  `OrderConfirmed` reached only one of them — on the dev broker 633 of 1,264 confirmed physical orders had
  no shipment and only 676 of 1,354 got a confirmation email. Fulfillment and Payments did the same with
  `StorefrontDuplicatedConsumer` (a duplicated store got its carriers OR its payment accounts). Nothing
  errors; per-fixture brokers in the integration tests hide it. Name a consumer for its service when the
  message is shared (`FulfillmentOrderConfirmedConsumer`, `EntitlementIssuingConsumer`);
  `ConsumerEndpointNameTests` (unit lane) fails on any queue two services would share, and
  `e2e-verify --live` L17b asserts the paid order reached Fulfillment AND Notifications. To check a live
  broker, map each queue's consumers to the client that opened their connection — every queue must be
  consumed by ONE service (several replicas of it are fine):
  `curl -s -u guest:guest localhost:15672/api/consumers | jq -r '.[] | "\(.queue.name) \(.channel_details.connection_name)"'`
  then `curl -s -u guest:guest localhost:15672/api/connections | jq -r '.[] | "\(.name) \(.client_properties.connection_name)"'`
  (the second column is `3commerce.<Service>.Api` / `3commerce.Workers.Notifications`).

- **Two consumers that write different columns of one row: give each its own row — never
  read-then-insert, and don't rely on an upsert either.** Catalog's carrier and payment readiness
  consumers shared `StorefrontServiceReadiness`. Both events for a new storefront arrive together, both
  saw no row, both inserted, and one failed with `23505` (PK). Retry hid it, so the only symptom was an
  error log per new storefront. An `INSERT … ON CONFLICT DO UPDATE` does NOT fix this here: the EF outbox
  runs every consumer in a **REPEATABLE READ** transaction (MassTransit's default), and its snapshot is
  taken at the inbox lock, before the consumer runs. A row that a concurrent transaction commits after
  that point makes the upsert (or a plain `UPDATE` of a shared row) fail with `40001 could not serialize
  access`. The fix: one table per signal, each written by its own consumer with a single schema-qualified
  upsert, and a view that combines them for readers. Tables with one writer per row never contend.
  The same holds for two events of ONE signal for one row (a carrier configured, then activated): run in
  parallel they fail with 40001, and the retried, older value can land last. Give such an endpoint
  `ConcurrentMessageLimit = 1` (Catalog `Program.cs`) so it applies them one at a time in queue order.
- **A projection 20–30 s late after a busy moment: the bus-outbox deliveries collided (ADR-0007 amendment
  2026-10-16).** After any pass of 10+ messages, MassTransit 8's `BusOutboxDeliveryService` runs up to SIX delivery
  transactions at once (more with replicas). Each locks the oldest batch with
  `… "OutboxState" ORDER BY "Created" LIMIT 1 FOR UPDATE SKIP LOCKED`. Under the outbox's REPEATABLE READ, a batch a
  sibling had just changed raised `40001 could not serialize access due to concurrent update`. The delivery then
  backed off 3 s, then up to 30 s, and EVERY pending message of the service waited.
  - Symptoms: `StorefrontReadinessCrossServiceTests` (30 s) and `AuditTimelineProjectionTests` (20 s) timed out on
    roughly one full run in four. They always passed alone, and resources were fine.
  - To confirm, run with `--logger "console;verbosity=detailed"` and grep
    `could not serialize access due to concurrent update` next to `OutboxState`.
  - Fix: `AddServiceBus` runs the DELIVERY transaction READ COMMITTED (`OutboxDeliveryIsolation`), which skips a
    changed row instead of failing. Consumers stay REPEATABLE READ.
  - Don't "fix" it with one delivery at a time (`QueryMessageLimit = 10`). That delivered about 70 msg/s, a 10.5k
    import took 2.5 min, and the next host's messages waited behind the backlog.
  - A test whose host stages a big outbox backlog lets it drain before disposing the host (`CatalogSearchTests`).
    Otherwise the next host on the shared DB delivers the backlog first.
- **…and parallel delivery does not keep publish order, so a "current truth" event needs `AsOf` (ADR-0043
  amendment 2026-10-16).** Each request or consumer that publishes is its own outbox batch. When Payments' "submitted"
  (readiness `false`) and "activated" (`true`) reached Catalog inverted, its blind upsert stuck on `false`.
  `ConcurrentMessageLimit = 1` only keeps QUEUE order. Fix: the event carries `AsOf` (the time the publisher read
  the state) and the projection keeps the newer copy (`… DO UPDATE … WHERE r."AsOf" <= EXCLUDED."AsOf"`). Since ADR-0100
  EVERY "current truth" projection does (offers, products, promotions, shipping policy, storefront config, supplier
  approval/warehouse, currencies; stock by a `Version`) through `ProjectionVersion`: a null `AsOf` (a legacy publisher)
  applies only to a copy that holds none, else it is dropped. So a test that hand-publishes one of these events over a copy
  a real publisher also feeds must stamp an `AsOf` newer than the publisher's — an undated override is silently ignored. To
  know a stale message was DROPPED rather than still in flight, wait on the consumer's inbox row
  (`Phase3Fixture.PublishAndAwaitConsumedAsync`), never on the read model. `ReadinessOutboxOrderingTests` bursts the outbox and then
  makes the two transitions. On failure it prints each delivery (value, AsOf, message id, retry, fault) and the
  stored row. The readiness test's own failure message also tells the cases apart: "no row" means the event never
  arrived, a row with a stale flag means an inversion.
- **One writer, several messages for one key: partition the endpoint by that key.** Support's
  `OrderSnapshotConsumer` is the only writer of `OrderSnapshot`, yet two `OrderConfirmed` for one order
  with different message ids (the inbox only dedupes a repeated id) consumed in parallel both saw no row
  and one failed with `23505`. `INSERT … ON CONFLICT DO NOTHING` does not fix it either: under REPEATABLE
  READ a conflicting row committed after the snapshot raises `40001 could not serialize access` instead of
  being skipped (checked on Postgres 17; READ COMMITTED skips it silently). Use
  `endpoint.UsePartitioner<T>(endpoint.CreatePartitioner(n), m => m.Message.Key)` from
  `.Endpoint(e => e.AddConfigureEndpointCallback(…))` (`OrderSnapshotConsumer.PartitionByOrder`; not a
  `ConsumerDefinition`, which `ConsumerEndpointNameTests` rejects). That overload sits on the endpoint's message
  pipe, outside the per-consumer outbox filter, so the second message for a key opens its transaction only
  after the first has committed. Unlike `ConcurrentMessageLimit = 1`, other keys still run in parallel. The
  partitioner is per process, so replicas competing for the queue can still race; retries cover that.
- **Several event TYPES that update one row: share ONE partitioner across them.** Ordering's
  `OrderStatusConsumer` applies CheckoutCompleted, OrderCancelled, RefundCompleted, PaymentDisputed and
  PaymentChargedBack to the same `Orders` row, and they arrive together (a dispute lost at once publishes
  Disputed + ChargedBack back to back; refunds follow each other). In parallel, all but one update failed
  with 40001, and the retried event could land after a later one: a partial refund retried after the full
  refund is skipped (the order is no longer Confirmed), losing `PartiallyRefunded` (a negative-control run
  reproduced it). `OrderStatusConsumer.PartitionByOrder` creates one `IPartitioner` and passes it to
  `UsePartitioner<T>` for every message type, keyed by order id, from
  `.Endpoint(e => e.AddConfigureEndpointCallback(…))` (a `ConsumerDefinition` fails `ConsumerEndpointNameTests`).
  An order's events then apply one at a time in queue order; other orders stay parallel. Per-type
  partitioners would still let two different event types of one order overlap.
- **A row shared by MANY keys (a counter), or written from outside the partition, needs more than a
  partitioner (ADR-0007 amendment 2026-10-11).** Per-storefront order numbers came from one
  `OrderNumberSequences` row read-then-incremented inside the confirming consumer; the endpoint is
  partitioned by ORDER id, so two orders of one storefront confirmed in parallel and collided (`40001`, or
  `23505` on the store's first order). Allocate such a value OUTSIDE the outbox snapshot: one
  `INSERT … ON CONFLICT DO UPDATE SET n = n + 1 RETURNING …` in its own READ COMMITTED transaction on its own
  connection (`OrderNumberAllocator`) — it queues on the row lock and never fails; a rolled-back consumer
  burns its value (gaps). Give that connection its own Npgsql pool (distinct `Application Name`): consumers
  that already hold every main-pool connection would otherwise wait on themselves. An HTTP endpoint that
  updates a row consumers also write (`mark-delivered` → `Orders`) gets an EF concurrency token — Npgsql maps
  a `uint` `IsRowVersion()` property to `xmin`, no column or DDL — and turns `DbUpdateConcurrencyException`
  into a 409 problem. A consumer keyed by something else (EmailVerified → every guest order with that email)
  must not update the rows itself: publish one per-key message (`GuestOrderOwnerVerified`) and consume it on
  the keyed endpoint through the SAME partitioner instance.

- **A business timeout must not live in process memory (ADR-0073).** The checkout saga's 30-minute timeout used
  to be a MassTransit `Schedule` on `UseInMemoryScheduler()`: every Ordering restart or redeploy inside the window
  silently lost it, leaving the checkout `AwaitingPayment` and its coupon `Reserved` forever. The deadline is now
  a column of the saga row (`CheckoutState.ExpiresAt`) and the `checkout-expiry` job fires it under a Postgres
  advisory lock. Two things to copy for any similar timer: (1) when you ADD such a deadline column to a table
  an older build still inserts into, give it a real DB default (`now() + interval '30 minutes'`), never the
  EF-generated year 1 — otherwise the sweep cancels every row the old replica writes during the rollout;
  (2) a sweep must never "cancel" a row whose owner has already finished (no saga) — that can be a paid order
  whose `CheckoutCompleted` is still in flight or parked in an error queue; count and alert instead
  (`ordering_checkout_orphan_attempts`). Also: a MassTransit `Schedule.Received` only fires for the message
  carrying the saga's stored token, so a sweep cannot just publish the scheduled message type into a `Schedule`
  — use a plain `Event` (as the checkout saga now does).

- **A row a webhook must find has to commit BEFORE the external call, outside the consumer outbox (ADR-0075).**
  A consumer's DbContext writes commit only after `Consume` returns (EF consumer outbox), so anything an external
  party can react to DURING the consume — a PSP charging a saved card and sending its webhook before the HTTP call
  even returns — cannot see those writes. `AuthorizePaymentConsumer` therefore writes the Payment through a
  context from a fresh DI scope (`IServiceScopeFactory`), committed before and after the PSP call. Two traps: (1)
  never ALSO write the same row through the consumer's own context — its open transaction then holds the row lock
  and the side context waits on it forever (self-deadlock); (2) read such rows through a fresh context as well —
  the outbox transaction runs at REPEATABLE READ, so after its first query it no longer sees rows another
  transaction committed later (e.g. a concurrent authorization that won the unique-index race). And a webhook for
  an id you don't know yet must not be acknowledged as processed: answer a retryable 4xx (409 — not a 5xx, which
  trips the 5xx SLO) and let the provider redeliver.

- **A single-SKU cart line's `VariantId` is `Guid.Empty`, not null (ADR-0078).** Ordering's cart gives a product with no
  variants a synthetic default variant whose id is `Guid.Empty`, and that id rides `CheckoutAttemptLine`, `OrderLine` and
  `OrderConfirmed` verbatim — while Fulfillment keeps such a product's stock under a NULL variant. Matching the two by
  `VariantId ==` finds no stock (checkout answered 409 OutOfStock for a fully stocked product in the first test run).
  Normalise `Guid.Empty → null` on any key that joins an order line to stock (`CheckoutEndpoints.StockVariant`,
  `ReservationService.Demand`).

- **A Warehouse offer needs stock to be sold (ADR-0078).** Checkout holds a Warehouse line's stock before charging, so a
  test, seed or e2e helper that checks out a Warehouse offer must stock it first (`Phase3Fixture.SeedWarehouseStockAsync`,
  `/api/fulfillment/admin/inventory/stock`) — else 409 `checkoutBlock` 26. A reused dev stack also burns a unit per paid
  (or 35-minute held) e2e checkout, so seed warehouse demo products generously.

- **Stock the variant the cart actually buys — all of them (ADR-0087).** A cart line added without a `variantId` buys the
  CHEAPEST variant (Ordering `SelectVariant`), while the catalog editor response lists variants by id — so
  `variants.0.id` is not the one checkout holds. The seed stocked only `variants.0` of `physical-multi-variant-tiered`;
  the variant every checkout bought drained to 0 on the owner's long-lived DB (release 690fe75b: seed + 6 Playwright
  specs 409 `checkoutBlock` 26). Stock every variant, on every run (`ensure_stock`: on-hand = target + what paid orders
  still hold — a paid order's hold never expires until it ships), and in a spec call `ensureSellableStock`
  (e2e-support/stock.ts) with the cart response's variant before checking out.

- **Ordering sells only what Catalog says is Active AND published there — and fails closed (ADR-0079).** A product copy
  alone is no longer enough: checkout also needs its `ProductStatusCopies` row (Active) and a `ProductPublicationCopies`
  row for THAT storefront, both from Catalog events. So:
  - a test that seeds Ordering's `ProductCopies` directly must call `Phase3Fixture.MarkSellableEverywhereAsync` (or use
    `SeedProductAsync`, which does), else 400 `checkoutBlock` 28 / 404 `cartRefusal` 6;
  - a test that makes a product through Catalog's API must wait for the status AND every publication copy, not just the
    `ProductCopy`, before checking out;
  - a database that predates ADR-0079 has no facts at all — run `POST /api/catalog/admin/products/republish-facts` once
    per tenant after upgrading (dev `--seed` does). It answers 202 and runs in the background as a self-chaining batch
    command; a consumer-outbox delivers its messages one per loop, so on a verbose-logging dev stack a 10 000-product
    catalogue takes ~10 min to reach Ordering (a synchronous first version 504'd at the gateway's 30 s after 7 500).
  Also: do not derive a unique test SKU from a UUIDv7's first characters (`$"X-{Guid.CreateVersion7():N}"[..12]`) — ids
  made in the same millisecond share that prefix and collide on `IX_Variants_Sku` (a 500 on the second product).

## Browser E2E (Playwright)

- **`dotnet <dll>` takes the CURRENT directory as its content root, so it skips the app's `appsettings.json` (audit E19).**
  `e2e-verify.sh` starts the Admin and Supplier Portal DLLs from the repo root. Any setting that lives only in the portal's
  `appsettings.json` is unset there. CI's Supplier Portal offered only English because `Localization:SupportedCultures`
  was never read, while locally (`dotnet run`, content root = the project) every locale showed. Pass
  `--contentRoot <project dir>` when a spec depends on the portal's config. The Admin discovers its cultures from the
  satellite assemblies, so it is unaffected.
- **Read a big table in ONE `page.evaluate`, not row by row through locators (audit E18).** Every locator call is a
  round trip. `currency-coverage`'s `feedRows` walked the Ledger page's 200 entries with a count plus two `innerText` calls
  per row: one poll took 19 s on a quiet machine, so under load a single poll used up the `expect.poll` budget and it
  reported the empty table it had read first ("Received: 0"). One DOM snapshot takes milliseconds and can't mix two
  Blazor renders.
- **Never run two Playwright invocations in the same `src/Storefront` at once.** Each run empties `test-results/` (the
  outputDir) when it starts, deleting the other run's trace recordings mid-test: `ENOENT …/.playwright-artifacts-N/traces/…`
  failures that say nothing about the code (seen in E17). Run them one after another, or from separate worktrees.
- **No fixed sleeps: wait for the condition (audit E15, `scripts/check-test-hygiene.sh`).** A `waitForTimeout` is too
  short on a loaded runner and wasted time on a fast one. Blazor Server re-queries over the circuit, so there is no
  browser request to wait on: wait for the page's own signal — `adminLoaded(page, heading)` (no "Loading…" left in
  `<main>`), a button re-enabled, or `expect.poll` until the table shows the filter's result. Images: `imagesSettled()`
  (`e2e-support/settle.ts`). Only an observation window for something that must NOT happen, or a known server TTL, may
  sleep, with `// e2e-sleep-ok: <reason>` on the line — the check fails any other.
- **Assert on the page's own confirmation text, not a word that may already be on the page (audit E15).**
  `getByText(/approved/i)` matched the proposed "Approved Trading …" name before the click, so the next API read raced
  the approval. Match the exact message (`"Request approved."`) and poll the API for the effect.
- **A prerendered Blazor page is re-rendered when its circuit connects, dropping DOM state set before (audit E15).** An
  opened `<details>` closed again. Wait for an interactive marker (`data-interactive="@RendererInfo.IsInteractive"`,
  SupplierPortal Home) before such an interaction, and leave a live Blazor page (`goto("about:blank")`) before a long wait
  so its own reconnect/reload can't abort your next `goto` (`net::ERR_ABORTED`).

- **An MFA E2E can't get a stale step-up by waiting, and a TOTP code works once (ADR-0085).** Signing in with MFA counts as
  a fresh step-up for 10 minutes, so `e2e-admin/step-up.spec.ts` makes a throwaway admin (`POST /api/identity/dev/admins`,
  Development only), signs it in with its password, and only THEN enrols it from a second API session — the browser's
  session belongs to an enrolled user with no strong verification. The gateway caches that session's introspection (with
  the old `mfa: none` posture) for 60 s, so the spec waits that out before the sensitive action. Never enrol the shared seed
  admin: every other admin suite signs in with a password only. Codes: Identity accepts the current step ±1 but each step
  once, so confirm with the PREVIOUS step's code and answer later prompts with the current/next one (`totp(secret, at)`).

- **A dashboard-panel failure naming a random panel ("Received: -1", "Test timeout of 60000ms exceeded") is a backend that died, not that
  panel.** `observability-portals.spec.ts` "every provisioned dashboard panel returns data" failed on `3commerce-slo / Availability,
  30 days` (2026-11-30, and once locally on 11-27) — but that query runs in 0.2 s. The failing panel is just whichever one the poll was
  on when **Loki was OOM-killed** (`docker events` `oom`, exit 137): Loki idles at ~1 GB and one all-streams `count_over_time` (the Logs
  overview / Mission Control panels) added 250–500 MB on a seeded stack, in a Colima VM with ~1 GB spare. Grafana then answers 400
  (`dial tcp: lookup loki` / `connection refused`, which `queryPanel` maps to -1) for the 30–40 s of the restart + 1 GB WAL replay, and
  the poll ate the test's default 60 s. Fixed in `deploy/observability/loki.yaml` + `GOMEMLIMIT` in `docker-compose.yml` (peak now ~1 GB,
  `--repeat-each=12` clean, 0 restarts) and the test has its own 300 s budget and prints the last query failure. Diagnose a repeat with
  `docker inspect 3commerce-loki --format '{{.RestartCount}}'` and `docker events --filter event=oom`.
- **A spec that mutates shared storefront state must clean up in fixture teardown, not just a `finally`.**
  When a test times out, Playwright disposes the test's `request`/`page` while the body is still suspended, so
  a `finally { await request.put(…) }` fails or never runs. The promotion specs once left two promotions ACTIVE
  on the EUR store (2026-11-30), which broke `storefront-coupons`/`storefront-promotions` later in the run.
  Use the `promotionJanitor` fixture (`e2e-support/fixtures.ts`): `track(id)` right after each create (its own
  API context deactivates them in teardown, idempotently, pass/fail/timeout), and `sweepStale()` at the start
  clears earlier crashed runs' `E2E promo|free ship|cash off|coupon ` leftovers. New mutating specs get the same
  treatment (a fixture with its own context), never an inline finally alone.

- **A seed POST gated by an async cross-service projection must retry until accepted.**
  `POST /api/support/rma` returns 404 until Support's `OrderSnapshot` projection lands, which lags
  when an earlier spec floods the bus. Fire-and-forget silently drops it and a later poll times out —
  raising the poll timeout does not help. Wrap the POST in
  `expect.poll(async () => (await request.post(…)).status(), { timeout }).toBe(202)` (stops on the
  first 202, so no duplicates), then poll the read model. Signature: passes alone, fails in the full suite.
- **Auth-heavy specs can hit the gateway's auth rate limit.** Production caps the identity mutations (login,
  register, convert-guest, verify-email, password-reset, MFA challenge/step-up) at 30/min per
  `{tenant}:{storefront}:{client IP}` AND 10/min per account (hashed email / MFA session) (ADR-0044, ADR-0081); the
  whole suite runs from one IP and signs the same seeded accounts in again and again. `run-all.sh` raises
  `RateLimiting__AuthPermitLimit` and `RateLimiting__AccountPermitLimit` for the bare-run dev/E2E gateway only. A 429,
  or a `beforeAll` user-create returning `undefined`, after adding specs means this budget — raise the dev/E2E lever,
  never weaken assertions or the production default.
- **ASP.NET's ForwardedHeadersMiddleware trusts EVERY peer when `KnownProxies` and `KnownNetworks` are both empty.**
  Clearing the loopback defaults to "trust nothing" does the opposite: any client's `X-Forwarded-For` is applied.
  `UseTrustedForwardedHeaders` (BuildingBlocks.Observability/ClientIp) therefore adds the middleware only when a proxy
  or network is configured (ADR-0081, pinned by `GatewayAuthRateLimitTests`). Likewise Next.js keeps a client-sent
  `X-Forwarded-For` and only fills in the socket address when there is none — count trusted hops from the right.
- **Never turn a broken precondition helper into a skip.** `driveCheckout()` once returned `false` on
  ANY error, so the three "after a real checkout" portal cases skipped on every local run while the
  real cause (global `products[0]` was an unapproved approval-gate fixture → checkout 400) stayed
  hidden — and so did a Loki that 503'd every full-size collector batch (4 MB ingester gRPC limit, see
  `deploy/observability/loki.yaml`). Skip only when the precondition is genuinely
  absent (no demo store); once it exists, throw with the step, status and body.
- **Don't re-click a synchronous action inside `toPass`.** The admin sample import runs inside the
  POST (6–40 s on a busy stack); a `toPass { click; expect(3 s) }` re-clicked as soon as the button
  re-enabled, which cleared the status and started another import. Click only while idle, then
  wait on the feedback locator itself with a timeout sized to the real work.
- **CI `browser-e2e` boots with the importer only.** Specs that need the `--data full` demo seed
  (AU/EU/US storefronts) must probe for it and `test.skip` when absent.
- **A component passed to `t.rich` needs a TAG in the message, not a `{placeholder}`.** next-intl calls a
  function value only for `<date></date>`. With `"Renews {date}"`, the function itself lands in the output and a
  server component crashes ("Functions cannot be passed directly to Client Components", the page shows only an
  error digest). Typecheck and lint pass, so only a browser test sees it (`subscription-pay-page.spec.ts` caught the
  account page). Fix it in all six locale files.
- **Import `test` from `e2e-support/fixtures` (or `e2e/fixtures`), never from `@playwright/test`.** The demo seed's
  product images live on third-party hosts (picsum.photos, placehold.co). When picsum's TCP connect hung, `onerror`
  never fired, so the admin broken-image guard counted 45 "broken" thumbnails and `waitForLoadState("networkidle")`
  in the screenshot spec waited out the 60 s test timeout. Neither failure had anything to do with our code. The
  shared fixture answers those hosts (and `/_next/image?url=<seed host>`) with a local stand-in, so image loads and
  network idle don't depend on them; lint rejects the bare import. To exercise the failure path, register a
  `page.route` that aborts (`abortExternalImages`): page routes beat the fixture's context route. A new external
  seed host goes in `lib/image-hosts.ts`, which the fixture reads. Also give every `networkidle` wait a timeout.
  Routing turns off Chromium's HTTP cache for the context, which is harmless against localhost.

- **A storefront in Preview is invisible to shoppers (ADR-0083) — E2E and seeds must use an ACTIVE store.** The path-slug
  demo stores used to stay in Preview ("activate needs a canonical domain") and every flow shopped them; since B4 a
  Preview store is 404 without an operator's preview link. `dev-dummy-data.sh` now gives each demo store its own demo
  host (`<slug>.demo.3commerce.localhost`) and activates it once its payment readiness has reached Catalog (retried). A
  spec that needs its own shoppable store takes it live the same way (domain → preview → payment account → poll
  activate; see `e2e/storefront-visibility.spec.ts`). In integration tests: a hand-published `StorefrontConfigChanged`
  must carry `Visibility: 4` — a message without it projects a PRIVATE store (fail closed) — and an override of a store
  Catalog also knows must carry an `AsOf` ahead of Catalog's, because `republish-facts` now re-sends every storefront
  config and would close it again.

- **Fill a React-controlled form only after hydration (audit E17).** After a native form POST redirects back to the
  same page, Playwright can fill the inputs before React hydrates; hydration then resets them to state (and re-ticks a
  default checkbox), the `required` submit never leaves, and a status line from the PREVIOUS submit still satisfies
  the assertion. Wait until the input carries React's `__reactProps$…` key (saved-card-billing-address `addCard`) and
  for the POST itself. Next 16's Turbopack dev server hydrates later than webpack's, which is what exposed it.

## Money

On any change to pricing, promotions, discounts, tax or subscriptions, ask: **what does this do to
refunds, to renewals, and to multi-storefront?** Every critical in the Sep 2026 pricing audit sat
where promotion-aware money crossed into code written before promotions — correct arithmetic fed from
the wrong source (refunds on list price, tax resolved by currency instead of storefront, renewals at
the undiscounted price, a resolver that ignores price-less offers). Two resolvers that look
interchangeable at a call site (`ResolvePricingOffer` vs `ResolveSupplyOffer`/`ResolveLineOffer`, formerly `ResolveOffer`) are not. Trace the number
into Support/RMA, Payments renewals, and a second live storefront sharing the currency.

Checkout shipping (Ordering + Fulfillment, ADR-0071):

- **Shipping is charged from a recorded Fulfillment quote, never a request amount.** A new order-creating path sends
  `selectedShippingQuoteId` (a `quoteId` from `POST /api/ordering/cart/shipping-quotes`, ADR-0080) or nothing (the flat
  fallback). Fulfillment's `POST /shipping/quote` is an estimate only: it records nothing and its `quoteId` is null.
  `selectedShippingAmountMinor` alone is a 400. A quote is bound to its tenant, storefront, ship-to country + postcode,
  expiry and **currency**. A carrier rate in another currency is refused, never converted, so quote with
  `currency = <cart currency>` and offer only in-currency rates. The flat fallback is per currency in MAJOR units
  (`ShippingCharge.DefaultFlatFallbackMajor`, `Shipping:FlatFallback:<ISO>`). An unlisted currency has NONE unless
  `Shipping:FlatFallback:Default` is set, so a fictional-currency test store needs a quote
  (`Phase3Fixture.SeedShippingQuoteAsync`) or that host setting (Phase 3 sets `Default = 4.99`; `QXF` stays `off`).
- **A quote prices the cart's contents (ADR-0080).** The parcel and origin are built server-side from the cart, and the
  quote row carries the cart signature (`ShippingCartSignature`: product/variant/quantity only). Quote AFTER the cart is
  final: adding, removing or changing a unit afterwards makes checkout refuse the quote (400, 30). A seeded test quote
  must be tied to the shopper's cart (`SeedShippingQuoteAsync(..., cartOf: shopper)`), or checkout refuses it too. The
  cart endpoint answers over the bus, so in the Phase-3 fixture start the lazy Fulfillment host first
  (`_ = fixture.Fulfillment.Services`), or the request times out into a 503. A variant's shipping dimensions reach
  Ordering only on `ProductUpserted`; a copy projected earlier packs as the default parcel until the product is re-saved.

Checkout tax (Ordering, ADR-0063 P1):

- **Never compute tax inline — ask `ITaxStrategy`** (`StorefrontRateTaxStrategy.For(storefrontCopy)`), and charge
  `TaxBreakdown.TaxMinor`, which IS `Σ line tax + shipping tax`. The total is rounded ONCE on the whole base and then
  split by largest remainder; rounding each line separately drifts a minor unit (3 × 333 at 10 % = 99 vs 100). A
  new order-creating path persists the line + shipping facts too, or its rows read `TaxCategory.NotRecorded` like a
  pre-P1 order. `TaxableBaseMinor` is NET of the tax in both regimes (inclusive: base + tax = what was paid).
  `ProductCopy.TaxMode` is never projected — don't start honouring it at checkout without an amount-change decision.
- **Pick the strategy with `TaxStrategySelector.For(storefrontCopy, turnover, now)` (ADR-0063 P1b), not
  `StorefrontRateTaxStrategy.For` directly.** A storefront whose `TaxJurisdiction` is an EU Member State gets the
  OSS-aware strategy: a cross-border EU sale over the seller's EUR 10,000 threshold is taxed at the DESTINATION rate
  (`EuVatRateTable`, local-midnight effective dates), so the same cart can carry different VAT by ship-to. The
  threshold's running total is Σ `ordering."EuDistanceSales"` per tenant per UTC year, written in the SAME
  transaction as the confirmed order — a new order-confirming path must write that row too, or the seller's
  turnover under-counts and a sale that should be OSS stays home-taxed. Destinations are PER LINE (ADR-0063 § 16):
  pass each line's `Fulfilment` and the bill-to country, or an e-book billed to France is taxed at the ship-to; a `ManualService` line
  (installation, assembly) is taxed WHERE PERFORMED — the ship-to, never the bill-to (owner decision 2026-11-15, final;
  `ManualServicePlaceOfSupplyTests`); record
  `TaxBreakdown.LineDestinations` on the lines (a split sale writes one `EuDistanceSales` row per destination). Pass
  the ship-to/bill-to REGION and POSTCODE too: a country alone cannot tell the Canaries (export, zero-rated) from
  Madrid, or Belfast (`XI`, OSS) from London (`EuVatTerritories`). An OSS subscription renews at its
  DESTINATION's standard rate in Payments (ADR-0063 § 16, OSS renewals): `SubscriptionRequested` carries the LINE's scheme +
  destination (`Order.LineTaxTerms`), and Payments rates it from `EuStandardVatRates` — its own COPY of Ordering's table.
  A change of law goes into BOTH tables (`EuStandardVatRateParityTests` fails otherwise). A `Domestic` cross-border
  subscription is RE-DECIDED at each renewal against Payments' COPY of the running total (ADR-0063 § 16, OSS threshold
  crossing): every `EuDistanceSales` row must also publish `EuDistanceSaleRecorded` (`EuDistanceSaleEvents.Recorded`) in
  the same transaction, or Payments' total under-counts; a settled renewal adds its own row (`SourceReference` =
  `renew-{id}-{seq}`).
- **The invoicing facts travel on the events (ADR-0063 P5) — never rebuild them by hand.** `OrderConfirmed` is built
  only by `OrderConfirmedFactory.From` (line ids, P1 tax facts, bill-to, buyer, `CapturedAt` = the order's
  `CreatedAt`). A new refund-requesting path states its attribution: `Lines` (order-line ids, amounts summing with
  `ShippingMinor` to `AmountMinor`) when it refunds particular lines, `Lines = null` + a `Kind` when it refunds an
  amount — a line list that does not add up makes the credit note disagree with the ledger.

Ledger postings (Payments):

- **Every `JournalLine` sets `Currency`.** Balances key on `(AccountCode, Currency)`; a blank currency
  drops out of the per-currency P&L but still counts per-store, so the two views disagree. Prefer the
  `Ledger.Debit/Credit` helpers; hand-built `new JournalLine { … }` must set `Currency = entry.Currency`.
- **OSS VAT goes to a per-destination account (ADR-0063 § 16).** The OSS part of a charge's tax is posted to
  `{store tax account}.oss.{CC}` (`Accounts.OssTaxFor`), the rest to the store's tax account: pass the split
  (`OssTaxSplit`, from `AuthorizePayment.OssTax` / `Payment.OssTax` / an OSS renewal) to `Ledger.Sale`, and pass
  `OssTaxReversals.ForAsync(...)` to `Ledger.Refund`/`Chargeback` — a reversal that omits it debits the store's account
  for VAT that was credited to France's, and both drift. Read a charge's tax with `Ledger.TaxOf` (it counts the OSS
  sub-accounts), never by the store's code alone. A Xero mapping matches codes EXACTLY: each OSS account needs its own.
- **Guard zero lines.** `ck_line_one_side` requires exactly one of Debit/Credit non-zero, so the
  net-revenue line is posted only `if (netMinor > 0)` (shipping-only or usage-metered orders net to
  zero). An unguarded zero line 500s the sale webhook and leaves the order unpaid.
- **Non-order charges post tax too (ADR-0063 P4).** A subscription renewal and a usage charge are shelf-priced
  (ADR-0038): on an inclusive store their tax is inside the charge, so posting them with `taxMinor: 0` books the
  GST/VAT as revenue. Use `RecurringChargeTax.For` (checkout's split) with the store's projected rate in force
  (`StorefrontLedgerAccounts.TaxRateBasisPoints`) and the subscription's snapshotted terms (`TaxInclusive`,
  `TaxExempt`). On an **exclusive** store the tax changes the CHARGE, not just the split (owner decision
  2026-10-15): resolve it BEFORE the provider call and charge `RecurringChargeTaxResult.ChargeMinor` (price + tax),
  then post gross = that charge, tax = the added tax — charging `PriceMinor` and posting a split books tax nobody
  collected. Any surface that shows a renewal amount on an exclusive store says "+ tax" (`CartRenewalResponse.TaxAdded`).
  An unprojected rate charges the bare price and logs an error (never a guessed rate, never a refused renewal).
  Each settled renewal / usage charge gets its own `Payment` row (`PaymentKind.Renewal` / `UsageCharge`, referenced by its
  `ChargeReference`), which is how refunds and disputes reach it and reverse its own tax — see "A Payment is no
  longer one per order" below.
- **A provider that RETURNS did not necessarily take the money.** `AuthorizeAsync` reports Failed / RequiresAction /
  Cancelled as an outcome, not an exception, so a `catch` alone is not a failure path. Any off-session charge
  (renewal, usage) must branch on `response.Outcome == Succeeded` before it advances state, credits anything or
  posts — a renewal advanced on a returned decline gave a free period while the ledger showed nothing (ADR-0057
  amendment 2026-10-27). Unsettled renewals dun to PastDue without advancing, so the retry keeps the period's key
  and pinned amount.
- **Retry a declined charge under a NEW idempotency key — but an unanswered one under the SAME key.** A provider
  replays a reused key's cached answer (Stripe: ~24 h), so retrying a decline under the same key just gets the
  decline back; yet retrying a call that threw (timeout, crash) under a new key can charge twice. Renewal attempts
  are recorded before the provider call (`SubscriptionChargeAttempt`, `Pending`): a Pending attempt is retried under
  its own key, an answered one is followed by `{periodKey}-a{n}` — and every attempt charges the amount pinned to the
  period, never re-priced (ADR-0057 amendment 2026-10-27).
- **A usage charge pays with the customer's DEFAULT saved card, found by tenant + email** (owner decision 2026-11-06,
  ADR-0057 amendment). Usage knows customers only by email, so `PaymentCustomer.Email` (learnt from the customer's
  claims on `/payment-methods`) is the join: a vault whose email is unknown has "no card". An auto top-up with no default
  card is SKIPPED (never attempted, never dunned), not charged to the host account. Read saved cards inside the charge's
  tenant scope (`DefaultSavedCard`, `RunInTenantScopeAsync`): they are under FORCE RLS, and a consumer has no request scope.
  Vaults opened before #332 have no email until the member revisits their saved cards — on an environment that ran a
  pre-#332 build, run the backfill tool's `payment-customer-email` command (`payment_customer_email_backfill`, runbook
  `order-confirmed-backfill.md`). It only FILLS a null email: a vault whose email differs from Identity's keeps it.
- **Payments' vaults and cards are under FORCE RLS: take the tenant from the caller, never from the tables** (ADR-0024
  amendment, owner decision 2026-11-15). `PaymentCustomers` and `SavedPaymentMethods` are read and written only through
  `PaymentsTenantScope` with the tenant the caller already holds (the `tenant` claim, the charge/subscription row,
  `AuthorizePayment.TenantId`); a scope-less "which tenant is this user in?" lookup returns nothing. A tracked
  `PaymentCustomer` saved after its scope ended is a `DbUpdateConcurrencyException` (the `UPDATE` sees 0 rows), so save
  inside the scope (`PaymentCustomerVault`). Superuser fixtures hide all of this; `PaymentCustomersRlsTests` and the live
  run (`payments_svc`) do not.
- **A per-LINE discount is subtracted from the LINE total, never from a unit price.** `RenewalDiscountMinor` (like
  `DiscountMinor`) is allocated per line, so a renewal is `UnitPriceMinor × Quantity − RenewalDiscountMinor`
  (`OrderLine.RenewalPriceMinor()`); `UnitPriceMinor − RenewalDiscountMinor` under-bills every multi-unit line and
  disagrees with the cart preview.
- **No-FX relabel posture (ADR-0041):** with no rate feed, a cost in another currency is relabelled
  into the order currency (with a once-per-order warning) rather than skipped — today only the carrier
  cost; COGS can no longer cross currencies (the supply offer is in the order's currency). Reconciliation identity,
  asserted in `MoneyFlowTests`: per currency C, Σ(each store's account in C) + shared/unattributed =
  the per-currency P&L value in C.
- **Every order belongs to a real storefront.** The gateway's synthetic default storefront
  `00000000-0000-0000-0000-000000000101` is not a store; `CheckoutEndpoints.Checkout` rejects it with
  400. Any new order-creating path (seeds, E2E helpers, `e2e-verify.sh` L-flows) must attribute a real
  storefront or skip — **and check out in that storefront's currency** (ADR-0059: a cart in another
  currency is a 400; the cart cookie is shared across stores on one host, so empty it between stores).
- **The checkout storefront must be a live `StorefrontTaxCopy` of the tenant — no copy, no sale** (ADR-0072). The
  gateway stamps its SYNTHETIC default store for every host without a mapped store (all of local dev, every `/{slug}`
  store), so "the gateway header wins" must treat that id as *no header*, or every path-based store breaks; the body /
  query `storefrontId` is the hint then. In-process integration tests have no gateway: `Phase3Fixture` seeds a real
  default store (`…0001`, EUR, 0 %) and stamps it for a request with no store header — a suite selling another currency,
  or needing its own store, seeds one (`fixture.SeedStorefrontAsync(...)`) and sends its id in `X-3C-Storefront-Id`.
- **Availability is decided per storefront AND currency, the same way in Catalog and Ordering** (ADR-0059):
  an offer only "covers" a line on its own store (or all stores) in its own currency. Change the covering
  rule in `ProductsEndpoints` and `OfferResolution.IsSupplyAvailable` together, or the listing and checkout
  disagree again.
- **One offer decides price, supply and cost; reversals reverse what was BOOKED** (ADR-0059 Amendment 2).
  `ResolveLineOffer` = the price-setting offer (`ResolvePricingOffer`) or, when the catalogue price stands,
  `ResolveSupplyOffer` (covering this store/all in the order's currency ∧ approved); both rank variant →
  store-scoped → `Priority`. It shares `Covers` with the gate, so change them together, and never take the
  supply from `ResolvePricingOffer` alone (it drops price-less and out-of-window offers) nor from
  `ResolveSupplyOffer` alone (a price-less offer could then ship a line another offer priced). Checkout
  snapshots the offer's unit cost on the line (`SupplierUnitCostMinor`); confirmation accrues that and records
  `BookedSupplierCostMinor`; RMA values returns from the booked figure. Never re-resolve offers for an existing
  order (an edited/re-scoped offer would book one cost and reverse another).
- **A Payment is no longer one per order** (ADR-0041 amendment 2026-10-28). Each settled renewal shares its
  subscription's order, and a usage charge has none (`OrderId` = empty). Only `Kind = Order` is unique per order.
  - Whenever you mean "the order's checkout payment", filter `p.Kind == PaymentKind.Order`. A bare
    `SingleOrDefault(p => p.OrderId == …)` throws as soon as the order renews once, and on Postgres the old
    unfiltered unique index refused the renewal's row.
  - A charge payment's reversals are referenced by its `ChargeReference` (`Payment.ChargebackReference`), never
    `{orderId}:…`.
  - Events about it carry `ChargeReference`, so order-level consumers (Ordering) skip them.
- **A money-path lookup of anything tenant-owned takes the ORDER's tenant, never `Tenancy:DefaultTenantId`**
  (ADR-0039 amendment 2026-11-26). Checkout picked the settling `PaymentAccount` in the host default tenant, so every
  other tenant's order matched none of its own accounts and fell back SILENTLY to the synthetic host-default PSP —
  wrong rail, wrong `cash.{provider}`, and the refund followed it. A table outside RLS does not fail loudly on the
  wrong tenant: it returns nothing and the code degrades. Carry the tenant on the message (`AuthorizePayment.TenantId`),
  fall back to the host default only for an old message and log it, and test money paths with a SECOND tenant — the
  seeded `…0001` is also the host default, so a single-tenant test cannot see this class of bug.
- **Record the thing a charge belongs to BEFORE asking the PSP for it** (ADR-0074, audit A4). Checkout used to
  authorize first and record the attempt + start the saga after: a saved card is charged off-session the moment
  Payments asks Stripe, so a timeout, a crash or a double submit left a captured payment with no order, and the old
  503 told the shopper "nothing was booked, retry" — a second charge. Now the attempt, `CartSubmitted` and the cart
  clear commit first (per-cart advisory lock), the payment key is the order id, and a retry with the same
  `Idempotency-Key` re-sends the attempt's STORED `AuthorizePayment`. Any new charging path: persist + key first, call
  the PSP second, and never answer a timeout with "nothing happened". Re-sending to the PSP under the same key is only
  safe with IDENTICAL parameters (Stripe refuses a reused key with different ones — the `existing` branch of
  `AuthorizePaymentConsumer` had dropped `SetupFutureUsage`) and only while the PSP remembers the key (Stripe 24 h;
  checkout re-attaches for 12 h).
- **`Payment.Status` and `Payment.RefundedMinor` are EF concurrency tokens (ADR-0076, ADR-0094).** Every UPDATE of
  a payment carries `WHERE "Status" = … AND "RefundedMinor" = <what it was read with>`, so two writers that race (the
  success webhook and the `OrderCancelled` consumer; two dispute events; a dispute and a partial refund) fail instead of
  silently overwriting each other: a webhook answers 409 (`WebhookOutcome.Conflicted`) and is redelivered, a consumer is
  retried. Load, change and save a payment in ONE context. Changing a payment you loaded earlier in another context, or
  from a test fixture's stale entity, now throws `DbUpdateConcurrencyException`.
- **Lock the payment row BEFORE any provider call that moves its money (ADR-0094).** A token only fails at the save —
  after the PSP has refunded. `ExecuteRefundConsumer` takes `PaymentRowLock.LockAsync` (`SELECT … FOR UPDATE`, inside a
  transaction) and loads the payment after it; under the consumer outbox's REPEATABLE READ the lock raises `40001` for a
  row changed after the snapshot, which the retry turns into a decision on fresh data. Copy that for any new money path.
- **A counter row many requests update (a usage balance) needs a row lock, and the sweep that changes it must not clear
  the change tracker (ADR-0095).** `UsageService` writers take `UsageBalanceLock` (`SELECT … FOR UPDATE`) inside a
  transaction and load the balance AFTER it — a tracking query returns an instance the context already tracks without
  refreshing it, so `LoadAsync` RELOADS a tracked balance. Don't `ChangeTracker.Clear()` between the per-balance
  transactions of a scheduled job: `JobExecutor` tracks its `JobRun` in the SAME scoped DbContext, and clearing it leaves
  the run "Running" forever (its final status is never saved). A unique index that backs an idempotency check must be
  unique for real (partial `WHERE … IS NOT NULL`), and blank keys normalised to NULL first or they collide.
- **Simulate a process restart with a fresh `ServiceProvider`, never a second start of the same harness (audit E9).**
  Restarting the Notifications worker's harness inside one provider failed on a disposed `LoggerFactory` (MassTransit
  binds its static log context to the provider's logger factory). `NotificationsDurabilityTests` builds one provider
  per "process" and seeds the first one's state through the database; copy that. A plain harness without the worker's
  wiring does restart, so don't take a passing toy repro as proof.
- **The MassTransit test harness does not observe what a consumer publishes through its EF consumer outbox.**
  `Harness.Published` stays empty for messages the outbox delivers after the commit (they are sent from the outbox, not
  the consume context). Register a sink consumer for the outcome messages and wait on `Harness.Consumed` instead
  (`PaymentsConcurrencyTests.RefundOutcomeSink`). A publish OUTSIDE a consumer (e.g. the webhook processor) is observed
  normally.
- **A refund debits contra-revenue, not the sale's revenue account.** `Ledger.Refund` reverses product revenue into
  `revenue.refunds` (or the store's own contra account), so after a sale and its full refund `revenue.sales` still
  shows the credit. A "back to zero" assertion must pair `revenue.*` and check that cash, tax and shipping net to zero.
- **A refund's reversal follows its attribution; the last one takes the remainder (ADR-0077).** A refund that names
  `Lines` (+ `ShippingMinor`) must put each line's tax in `RefundLine.TaxMinor` (the tax INSIDE its amount, in both
  regimes): Payments reverses exactly Σ line tax and the named shipping — the credit note's numbers — and pro-rates only
  amount-only refunds. Lines that don't add up to the amount are treated as amount-only. On a tax-EXCLUSIVE store a
  refund of a line's value must ADD its tax (`OrderSnapshotLine.Refund`); forgetting it under-refunds every US/CA return.
  The reversal that completes a payment (and every chargeback) takes the tax + shipping still standing from the earlier
  refund ENTRIES (`PaymentReversals`) — never re-round a "final" share. `Payment.ShippingMinor` is shipping INCOME, net
  of the shipping's own tax: on an inclusive store send the charge minus its VAT, or the sale books that VAT twice.
- **A payment for a cancelled order is refunded, never confirmed (ADR-0076).** Anything new that publishes
  `OrderCancelled` must only do so for an UNPAID order: Payments refunds a captured payment of every order it sees
  cancelled. (The admin cancel endpoint used to allow Delivered/Refunded orders.)
- **A problem+json extension must not reuse an RFC 9457 member name** (`type`, `title`, `status`, `detail`,
  `instance`): `TypedResults.Problem(extensions: …)` lets an extension called `status` overwrite the numeric status
  with a string, and every client reading `status` breaks. Name it for what it is (`attemptStatus`, numeric).
- **A valid webhook signature is not authorization to change THAT payment (ADR-0092).** Each registry secret belongs to a
  payment account (or the platform), and `PaymentEventProcessor` checks the signer against the payment's
  `PaymentAccountId` AFTER resolving the payment (including the `metadata.order_id` attach) and BEFORE any write; a
  refusal clears the change tracker. So: any new code path that creates a `Payment` for a configured account must set
  `PaymentAccountId`, and any new event kind must reach a write only past that check. Feed an internal event through
  `ProcessAsync(ev, ct)` (= `WebhookSignature.Internal`), never a real delivery. The tenant `admin` role template is
  `TenantPermissionKeys`, NOT every permission — a platform-only permission (`PermissionDef.PlatformOnly`) is never in
  a role, and its PEP check needs `platformOnly: true`.

## Privacy and telemetry

- **Never log a secret or a full email address outside Development — the logs ship to Loki.** The
  Notifications `LoggingEmailSender` once logged every email body (verification and password-reset links are
  bearer secrets) at `Information` with no environment guard (observability audit P0-2). Now only a
  `Development` host logs full emails (the live lane greps links from `.run/notifications.log`); every other
  environment logs subject, reference and a `rcpt-<sha256/12>` recipient hash, and `EmailSenderGuard` refuses
  to boot a non-Development worker unless `Notifications:Email:AllowLoggingSender=true` acknowledges a sandbox.
  Any new log line carrying user data follows the same rule: gate on `IsDevelopment()` or log a pseudonym.
- **The collector redacts as a backstop, not a licence.** `transform/redact` (dev
  `deploy/observability/otel-collector-config.yaml` + the Helm copy — keep them identical) strips `token=`/
  `password=` values, `Bearer` credentials and email addresses from log bodies and log/span attributes, and
  deletes `Authorization`/`Cookie` attributes. It only sees OTLP: console output and `.run/*.log` are not
  redacted. Keep its regexes free of backslashes and dollar signs (OTTL string escaping + collector env
  expansion); validate a change with `otelcol-contrib validate --config=…` on the pinned 0.165.0 (ADR-0065). A
  `$` the collector must keep (an OTTL capture group) is written `$$1`.
- **Retention is explicit:** Loki 30 d (compactor `retention_enabled` + `delete_request_store` — retention is a
  no-op without both) and **12 months for `{log_category="security"}`** (`retention_stream`; the label exists only
  because the collector's `groupbyattrs` lifts `log.category` onto the resource — Loki can index resource
  attributes, never log attributes), Tempo 48 h dev / 14 d Helm, Mimir 30 d dev / 13 months (`395d`) prod values,
  the dev Prometheus scrape view 15 d (a `command` flag — overriding `command` drops the image defaults, so they
  are repeated there).
- **Collector 0.165 ids are snake_case** (`otlp_grpc`, `otlp_http`, `prometheus_remote_write`, `k8s_attributes`,
  `resource_detection`). The old ids still load but warn; a release will drop them, so a clean start must log no
  `deprecated` line. OTTL paths need their context prefix (`log.body`, `span.attributes`).
- **Grafana expands `$VARS` in contact-point settings, not in alert-rule annotations** — `contact-points.yml` gets
  `$ALERT_EMAIL_TO` that way, but a rule annotation written `$$labels` stays literally `$$labels` (checked via
  `/api/v1/provisioning/alert-rules`); templates use plain `$labels`/`$values`. (Datasource files DO expand, hence
  `$${__value.raw}` in `lgtm.yml`.)
- **The GlitchTip error inbox (ADR-0067) has three traps.** (1) Sentry .NET 7 no longer initialises the SDK from the
  logging integration (`SentryLoggingOptions.Dsn` is an obsolete-error) — `ErrorTracking` calls `UseSentry`
  (`Sentry.Extensions.Hosting`). (2) ASP.NET Core's exception handler clears the endpoint BEFORE it logs, so the
  route template comes from `IExceptionHandlerFeature.Endpoint`, and its hosting log scope turns the raw
  `RequestPath` into a tag (dropped by `TelemetryScrubber`). (3) The problem+json `traceId` is the full W3C id
  (`00-<trace id>-<span id>-01`), not the 32-hex trace id GlitchTip's `trace_id` tag holds — split it. Every
  `IProblemException`/`BadHttpRequestException` 4xx is logged at Error too; `ClientErrorExceptionFilter` keeps them
  out of the inbox, so do not "fix" a missing 4xx issue.
- **Pyroscope (ADR-0068) traps.** The .NET profiler is Linux-only: on the Mac nothing .NET is ever profiled, so an empty
  `service_name` list in dev is normal (Pyroscope profiles itself). An EMPTY store still answers `SelectMergeStacktraces`
  with a flamegraph (one `total` node) — assert on frames you know (L20d pushes its own folded profile to `/ingest`).
  Pushed data becomes queryable only after the v2 segment flush (~10–30 s), and `LabelValues` needs `start`/`end`.
  A single-instance Pyroscope 2.x holds `/ready` at 503 for 15 s (`-metastore.min-ready-duration`, meant for rolling
  cluster updates; set to 0 in dev). The `profiler` stage must stay byte-identical across the 17 .NET Dockerfiles
  (`ProfilingTests`) and the image must never set `CORECLR_ENABLE_PROFILING` itself.

- **Alert on a counter's first event with `m - (m offset W or m * 0)`, not `increase()`** (ADR-0089). An OTel counter
  series is born at its first increment — value 1 — and every restart is a new series (new `service_instance_id`).
  `increase()`/`rate()` need two samples of the same series, so the FIRST orphan refund / stock shortfall / failed refund
  after a restart never shows. Also: an alert whose metric can be missing must not be `noDataState: OK` unless something
  else alerts on the source being gone (`tc-rabbitmq-down`, `tc-postgres-down` alert on no data) — that is how the
  `_error` queue rule sat inert in production for months (audit ops 13). `scripts/check-alert-rules.sh` proves each
  rule's query runs and its source exists on the live stack.
- **Mimir's active-series ceiling is a restart budget.** Each process start mints a new `service_instance_id`, so every
  restart adds a full set of series that stays in Mimir's head for ~2 h. At the default `max_global_series_per_user`
  (150k) a day of dev restarts filled it and Mimir silently dropped every NEW series — all freshly restarted services
  and the collector's heartbeat — for ~50 min ("OTel collector down" while the collector was fine, 2026-12-10). Now
  300k (dev, in-chart, prod values). When metrics vanish only for recently restarted things, check
  `curl -s localhost:9009/metrics | grep cortex_discarded_samples_total` first.

## Gateway (the public origin)

- **A `.RequireStepUp(...)` endpoint answers 400 before 403 for a malformed body (ADR-0085).** Minimal-API request
  validation (`AddValidation`, `[Required]` …) runs before the step-up endpoint filter, so a test of the step-up refusal
  must send a VALID body or it sees the 400. Harmless in production (nothing changes, nothing secret leaks), but it is why
  `StepUpEnforcementTests` builds real bodies. An in-handler `StepUpGate.DenyUnlessFresh` runs wherever you put it — refunds
  call it after the permission gate and BEFORE the idempotency guard, so a refused attempt never stores a response under
  the key the Admin re-sends after the step-up.
- **A successful MFA verification must drop the cached session, or the retry is refused again.** The gateway caches an
  introspection for ≤ 60 s and Identity may cache it in Valkey: after `POST /mfa/step-up` both still carry the OLD
  `auth_time`. `StepUpAsync` invalidates Identity's entry and `SessionAuthMiddleware` removes its own after any 2xx
  step-up / challenge / enrol-confirm. Another gateway replica keeps its entry until the TTL — the Admin re-prompts once
  (`StepUp.Again`) rather than failing.

- **A route's catch-all proxies EVERY path under it — including a service's `/internal/*`.** Each YARP route is
  `/api/{service}/{**catch-all}` with the prefix stripped, so `/api/identity/internal/introspection` and
  `/api/identity/internal/authz/decide` (the PDP) answered from the internet until gateway_block_internal_paths:
  "the gateway has no /internal route" was never true. The early middleware in `src/Gateway/Program.cs` now 404s
  `/api/{service}/internal[/…]` (and `/api/*/health*`) before the proxy. A new service-to-service endpoint goes
  under `/internal/` + `.ExcludeFromDescription()` (GatewayConfigTests enforces both); never rely on "no route"
  for privacy. Live twin: e2e-verify L4/L4b — test with a body the service would reject (400/401), since a 404
  from the service itself proves nothing.
- **An order-scoped endpoint outside Ordering needs the order's OWNER on its local copy.** `CustomerPolicy` only says
  "someone is signed in" — and admits operators too. Support's routes keyed by an order id (refundable lines,
  `POST /rma`, the order's tickets/RMAs, attachments) checked nothing else, so any order id unlocked someone else's
  order — the lines route even anonymously — until support_order_ownership (ADR-0018 amendment 2026-11-27). The
  claims carry `sub` (the user id), never the email, so the event feeding the copy must carry the user id
  (`OrderConfirmed.UserId`) and the copy must store it. Compare it with `sub`; answer **404, not 403** (an id must
  not confirm existence); treat a missing owner (guest, or a row projected before the field existed) as "not yours",
  and backfill the old rows (`order-confirmed-backfill support-order-owner`). A consumer that skips an existing row
  must learn to FILL the new field, or a re-sent event can never repair it. Pinned by `SupportOrderOwnershipTests`.

- **Never decide a cookie's `Secure` flag from the request (`Secure = Request.IsHttps`).** TLS ends at the ingress, so
  every hop behind it is plain http and the flag silently never got set — on Identity's session cookie, Ordering's
  cart cookie and the storefront's re-set `3c_session` (audit F-G). Cookies come from ONE policy per surface
  (ADR-0082): storefront `lib/cookie-options.ts`, .NET `CookieSecurity` (`UseCookieSecurity()` early in the pipeline).
  Likewise a new third-party browser dependency must be added to the CSP (`lib/security-headers.ts` /
  `SecurityHeaders.cs`) — `security-headers.spec.ts` fails on any `securitypolicyviolation`. An inline `on*=` handler
  in a `.razor` file runs only if its hash is in the Blazor CSP (`SecurityHeadersTests` recomputes it). Two framework
  headers pre-empt ours: Blazor Server's own `frame-ancestors 'self'` CSP on interactive pages (switched off with
  `ContentSecurityFrameAncestorsPolicy = null`) and antiforgery's `X-Frame-Options: SAMEORIGIN` (overwritten to DENY).

- **A minimal-API form post that reads `Request.ReadFormAsync()` is NOT antiforgery-checked**, even with
  `app.UseAntiforgery()` and an `<AntiforgeryToken />` in the form — the middleware only validates, and only form
  BINDING (`IFormCollection`, `IFormFile`, `[FromForm]`) refuses an invalid token (400). The Admin / Supplier Portal
  `/auth/login` + `/auth/logout` were CSRF-able that way until audit B5 (ADR-0084). Bind the form, and put
  `UseAntiforgery()` AFTER `UseAuthentication()`/`UseAuthorization()`: a token rendered for a signed-in user (the
  sign-out form) fails against the anonymous user an earlier antiforgery middleware sees. Pinned by
  `AdminSessionTests` / `SupplierSessionTests`.
- **A portal cookie that carries an Identity session must be re-checked against Identity.** Cookie-auth tickets are
  self-contained: revoking the session at Identity changed nothing for the Admin until `AddPortalSessionCookie`
  (per-request `GET /api/identity/session`, ≤ 60 s cache). Any new surface that stores the session token in its own
  cookie uses it, and its sign-out must POST `/api/identity/logout` (ADR-0084).
- **`System.Net.IPNetwork.TryParse` accepts host bits** (`10.0.0.1/8` parses as `10.0.0.0/8`); only syntax errors
  fail. Don't rely on it to reject a sloppy allowlist entry.

## Release tooling and CI

- **A `skipped` gate is not a green gate.** `browser-e2e`, `compose-smoke` and `kind-deploy` are skipped when the
  `changes` path filter sees no code change. A failed `changes` job (or any failed `needs:`) also skips them, and
  GitHub's required checks accept a skipped job. Since audit C5, `promote.sh` accepts a skip only if the last commit
  where the gate ran was green, reached through commits whose `changes` passed (ADR-0058 amendment 2026-12-16).
  If a docs-only tip is refused with "last code commit … is failure", fix that commit's gate forward. Don't push
  another docs commit hoping it clears.
- **SSH pushes stall or drop while a slow pre-push hook runs.** The connection opens, the `dotnet format` hook runs
  for minutes, and the idle SSH session dies. Worse, an unbounded `git push` once hung `promote.sh` for ~20 minutes.
  The release scripts now bound every git/gh call and send SSH keepalives (`scripts/lib/net.sh`). For your own pushes,
  set `ServerAliveInterval 15` / `ServerAliveCountMax 4` for `github.com` in `~/.ssh/config`. Alternatively, push over
  HTTPS with gh credentials (`gh auth setup-git`, then push to `https://github.com/lal3in/3commerce.git`).
- **A gh error is not the outcome.** A GitHub 502 can arrive after the merge has already happened. Re-read the state
  (`gh pr view <n> --json state`) before acting on a failed `gh pr merge`; `pr-merge-on-green.sh` does this.
- **Concurrency groups replace queued runs.** Even with `cancel-in-progress: false`, a group keeps one pending run and
  cancels the older pending one. That is why only PR runs share a group in `ci.yml`. Every push to a stage branch has
  its own group, so a stage commit never ends up with cancelled checks that `promote.sh` would refuse.

## Local dev stack

- **`53300 too many connections` from the shared dev Postgres.** Every service pool defaults to Npgsql `Maximum Pool Size=100`; 14 databases + 13 services + the worker, with a heavy Playwright run, held ordering_svc 38 and audit_svc 30 connections and hit the default `max_connections=100` (2026-12-01). Local Postgres (`docker-compose.infra.yml`, `docker-compose.db.yml`, Helm chart) now runs `max_connections=300` (~10 MB per backend). Check with `docker exec 3commerce-postgres psql -U postgres -c 'show max_connections'`; an existing container needs `infra_down`/`infra_up` to recreate (volumes are kept). Since ADR-0087 every service connection string also caps its pool (`Maximum Pool Size=16`, 14 × 16 = 224 < 300 − headroom; `ConnectionPoolBudgetTests`): a new service, a raised cap or a second replica must still fit that sum.
- **Docker `MemTotal` is below the colima size.** A 6 GiB colima VM reported 5.77 GiB, failing `build-images.sh`'s `require_docker_memory 8`; a 10 GiB VM reports ≈9.7 GiB. So 9 GiB is the floor for an 8 GiB preflight, and the dev VM is 10 GiB / 4 CPUs (`colima stop && colima start --cpu 4 --memory 10`). Loki was also OOM-killed at 6 GiB (#365).
- **The seed import can 504 on a cold stack — and then it did NOT run.** `POST /api/catalog/admin/import-runs` imports
  inside the request; the gateway gives a request 30 s (`ActivityTimeout`). Cold (right after start) it takes 12–18 s and
  occasionally passes 30 s: the gateway answers 504, the aborted request cancels the import (catalog `499`, the ImportRun
  row never gets `CompletedAt`). Warm it takes ~7 s. `dev-up.sh` retries it (idempotent upsert); anything else that
  seeds right after a start should too, or call catalog on `:5102` directly.
- **The infra is all-or-nothing — never start/stop individual infra containers by hand; use
  `scripts/dev-up.sh` / `scripts/dev-down.sh`.** The set (every `docker-compose.infra.yml` service under
  `portals` + the observability services borrowed from `docker-compose.yml`) has ONE definition,
  `scripts/lib/infra.sh`. A hand-started postgres + rabbitmq + valkey passes every port check while Kafka,
  pgAdmin and the whole telemetry pipeline are gone. `scripts/doctor.sh` reports `up` / `down` /
  `PARTIAL (missing: …)` and exits 1 on PARTIAL; `dev-up.sh` heals PARTIAL to full; `e2e-verify.sh --live`
  refuses to run on it. A Colima/Docker restart is a classic source: only the borrowed observability services
  carry `restart: unless-stopped`, so they come back on their own and the rest do not.
  Running dev-up from another checkout/worktree recreates postgres/pgadmin (their bind-mount source path
  changes) — expected and harmless: the data lives in the named volumes.
- **Never `pkill -f` a pattern that could match stack processes** — it has killed the running
  stack's own services mid-seed. Target explicit PIDs; ports are the source of truth
  (`lsof -nP -iTCP:<port> -sTCP:LISTEN`). `scripts/lib/procs.sh` (`reap_port`, `prune_stale_pids`)
  is the shared reaper.
- **Never `docker volume prune`.** Once the stack's containers are removed, the named
  `3commerce-infra_pgdata` volume shows as dangling and a prune destroys the dev database. Remove
  leaked volumes by explicit id.
- **`docker exec … <<'SQL'` without `-i` silently does nothing** (stdin isn't forwarded). Use
  `psql -c '…'` or `docker exec -i`.
- **Ephemeral service hosts ignore `ASPNETCORE_URLS` unless started with `--no-launch-profile`** —
  `launchSettings.json`'s port wins, and curls against the env-var port return empty (this once
  overwrote `docs/api/*.openapi.json` with empty output).
- **The Docker VM clock drifts after macOS sleep.** Loki/Prometheus *instant* queries with relative
  windows (`[15m]`) then return empty while data exists (`[1h]` still works). In tests use
  `query_range` with client-supplied start/end.
- **Missing logs after a seed? Check Loki's discard counters before the query.** `curl -s localhost:3100/metrics
  | grep loki_discarded` names the reason. `rate_limited` (HTTP 429) is delayed, not lost — the collector backs off
  and retries; at Loki's default 4 MB/s the catalog import was refused for minutes, hence the 16 MB/s limit
  (2026-11-19). `line_too_long` is LOST: one line over 256 KB used to fail the whole push with a 400 that the
  collector drops as permanent (25k unrelated records went with one 576 KB EF SQL line), hence
  `max_line_size_truncate: true`. Don't "fix" either by raising limits wholesale — 64 MB/s got Loki OOM-killed in
  the 6 GB VM.
- **Seed orders the way a shopper would, and never file a failed checkout under `allowed_4xx`.** The
  `--data full` seed once walked EVERY tenant storefront (dozens of Draft/Paused E2E leftovers → "not
  currently open for orders"), reused per-user carts that a failed checkout left full (every later add/
  checkout of that user failed too), and bought subscriptions without a saved card — 30 of 49 checkouts
  400'd while the run looked green. `dev-dummy-data.sh` now orders only on its own live demo stores,
  for products sellable there, from an emptied cart, and a failed checkout prints its body and exits 4.
  It also never publishes "e2e" fixtures to the demo stores: E2E leftovers shift the global catalogue
  pages, and a scenario fixture as a store's first product breaks the PDP/cart/offer specs.
- **A renamed query parameter is silently ignored, not rejected.** `GET /api/catalog/admin/offers`
  renamed `productId=` to `product=` (#255); the seed's dedupe kept sending `productId=`, got every offer
  of the supplier back, and skipped all but one per-store COGS offer for weeks. When a caller filters a
  list, also check the filtered field in the response.
- **Don't edit a script while it runs** — bash reads incrementally, so editing `run-all.sh`
  mid-boot corrupts the running instance.
- **The storefront audit gate is production-only, at `high`.** CI `browser-e2e` and `e2e-verify.sh` A8b run
  `pnpm audit --prod --audit-level high` in `src/Storefront`: dev-only packages (eslint, playwright, tooling)
  never ship, and their advisories would turn the gate red on upstream noise we can't act on; moderate/low
  prod findings are reported, not blocking. When a prod finding sits in a transitive dep that a pinned parent
  bundles (next 15.x bundled `postcss@8.4.31`), fix it with an `overrides` entry in
  `src/Storefront/pnpm-workspace.yaml` (`next>postcss: ^8.5.33`, then `pnpm install`) rather than
  `pnpm audit --fix` / a forced upgrade, which would jump `next` a major version.
