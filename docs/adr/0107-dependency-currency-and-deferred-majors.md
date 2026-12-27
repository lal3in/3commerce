# ADR-0107: Dependencies are current on the LTS line; deferred majors are recorded and silenced

Status: Accepted (audit E17, quality "Outdated" findings + the Dependabot PRs that audit C5 enabled)

## Context
The quality audit found every ecosystem behind:
- Storefront: next 15.5 (16.x out), react 19.1, eslint 8, typescript 5.9, playwright 1.61, tailwind 4.1.
- .NET: OpenTelemetry 1.15/1.16, Stripe.net 48.4, StackExchange.Redis 2.8, Quartz 3.18, Confluent.Kafka 2.14 and
  Testcontainers 4.12; EF Core, Npgsql and ASP.NET had 11.x releases out.

Dependabot (C5) then opened grouped PRs:
- #392: actions, all majors.
- #393: base images, dotnet 10 -> 11 and node 22 -> 26.
- #394 / #395: storefront minor/patch and majors.
- #406: NuGet minor/patch, superseding #396.
- #397 / #407: NuGet majors. Dependabot closed both itself ("updatable in another way").

Two lines are fixed by the owner: the stack stays on **.NET 10 LTS**, and **MassTransit stays on 8.x** (9 is commercially
licensed).

## Decision
**Patch and minor first, then each major on its own.** A major is taken when it builds and passes every test and gate
with small, safe changes. Otherwise it is listed here with its reason and silenced in `.github/dependabot.yml`, so it
doesn't nag.

### Upgraded
| Ecosystem | Change | What it took |
|---|---|---|
| NuGet (minor/patch) | MassTransit 8.5.13; EF Core / ASP.NET / Extensions 10.0.16; Npgsql 10.0.4; OpenTelemetry 1.20.x; Confluent.Kafka 2.16; Quartz 3.22.15; Sentry 7.1; Pyroscope 1.6.3; IdentityModel 8.26; Microsoft.OpenApi 2.13.1; Test.Sdk 18.13; Testcontainers 4.17; SSH.NET 2026.0.1 | The native Pyroscope profiler in every .NET image moves to 1.6.3 with its two SHA-256s re-pinned. JwtBearer 10.0.16 still resolves IdentityModel 8.19.2 -> `Microsoft.Bcl.Cryptography` 10.0.2 (NU1903), so BuildingBlocks.Infrastructure now references the pinned 10.0.16. |
| StackExchange.Redis 2.8 -> **3.6** | New IO core, no API changes, RESP3 by default (Valkey 8 speaks it). Admin commands through `Execute` now need `AllowAdmin`; none are used. | The brownout test moves off obsolete exception constructors; the E10 outage handling is unchanged. The Valkey span beta is built against 2.x, and new `RedisTracingTests` pins that it still records a span on 3.x. |
| Stripe.net 48 -> **53.3** | Pinned API version 2025-08-27.basil -> 2026-12-16.endive. | One rename: SetupIntent `payment_method_types` -> `allowed_payment_method_types` (the BECS/SEPA mandate setup). Stripe.net 51's SetTracker can send an assigned `null` as an empty value; new `StripeRequestShapeTests` pins that absent customer, method and future usage are omitted. The webhook parsing (`payment_intent.*`, `charge.dispute.*`), the A6 cancel read-back and the E4 balance-transaction fee pass unchanged against their fixtures. |
| xunit.runner.visualstudio 3.1 -> **4.0** | xUnit v3 4.0 support and a shutdown-ordering fix. | Nothing: our xUnit v2 projects run unchanged. |
| Storefront minor/patch | react 19.3, next-intl 4.17, faro 2.18, tailwind 4.3, @playwright/test 1.66, @types/* | `@opentelemetry/api` is held at 1.9.1 by a pnpm override. faro's `^1.9.0` now resolves to 1.10.0, but the OTel JS SDK 2.12 that @vercel/otel and faro use peer-requires `<1.10.0`, and two copies of the global API would split the tracer registry. |
| next 15.5 -> **16.5** | Turbopack builds by default; `next lint` is gone; the `middleware` convention is now `proxy`. | `middleware.ts` -> `proxy.ts` (`export function proxy`), logic unchanged. `eslint.config.mjs` is the old `.eslintrc.json`, rule for rule, on eslint-config-next 16's flat configs. react-hooks 7's new `set-state-in-effect` rule is off: its nine hits are deliberate post-mount swaps. next rewrote `tsconfig.json`. The `next>postcss` override is gone: next 16 ships a patched postcss. `agentRules: false` stops `next dev` writing its own `src/Storefront/AGENTS.md`. Specs: dev-tools overlay text, Turbopack dev detection, wait for hydration before filling a redirected form. |
| eslint 8 -> **9**, typescript 5.9 -> **6.0**, @types/node 24 -> **26** | ESLint 9 is required by eslint-config-next 16. TS 6 is the last TypeScript with a JavaScript API. | Nothing beyond the flat config. |
| Node 22 -> **26** (LTS) | Storefront image `node:26-alpine` and CI `setup-node` 26. | Node 25+ ships no corepack; the image already installs pnpm with npm. |
| GitHub actions | checkout 7, setup-dotnet 6, setup-node 7, upload-artifact 7, paths-filter 4, buildx 4, build-push 7, setup-helm 5, kind-action 1.15 | The majors move to the Node 24 action runtime (hosted runners qualify) and remove inputs we never set. SHAs were re-resolved from the tags; C5's version comments are kept. |

### Deferred (silenced in dependabot.yml)
| Major | Why | Breaking changes to plan for |
|---|---|---|
| .NET 11: EF Core, ASP.NET, Extensions, Npgsql 11, `Microsoft.Bcl.Cryptography` 11, dotnet 11 images | Owner rule: the stack stays on .NET 10 LTS. | The next LTS move: SDK, images, EF provider, migrations bundle. |
| `Microsoft.OpenApi` 3 | `Microsoft.AspNetCore.OpenApi` 10 requires `[2.13, 3.0)`; 3.x is the ASP.NET Core 11 line. | Comes with .NET 11+. |
| OpenTelemetry 1.21+ (a minor, silenced as one) | `OpenTelemetry.Api` 1.21 depends on `System.Diagnostics.DiagnosticSource` **11.0.0** on net10.0: a .NET 11-line BCL package that overrides the LTS one. 1.20.x patches still come. **Owner may override** if an 11.x BCL package is acceptable. | Small: bump the OTel family together, plus the Valkey span beta to the matching version. |
| MassTransit 9 | Commercial licence (unchanged rule). | — |
| Quartz 4 | The scheduler uses the **ADO persistent job store** on Postgres (`UsePersistentStore`), so 4.0 needs a mandatory schema migration (columns become required, the acquisition index reshaped, a new table), rolled out across a mixed-version window. The API is rewritten too: `IJob.Execute(context, CancellationToken)`, `Task` -> `ValueTask`, `Quartz.Extensions.Hosting` merged into `Quartz`, listeners take a scheduler parameter. Cron parsing and daylight-saving fire times change. | It touches the C4/A3 jobs, `JobExecutor`, its run lock and `JobControl`: a work package of its own, with a schema migration per service and a cron audit. |
| TypeScript 7 | The native port has no JavaScript API, and typescript-eslint / eslint-config-next peer-require `typescript <6.1.0`. | Wait for typescript-eslint support. |
| ESLint 10 | eslint-plugin-react, eslint-plugin-import and eslint-plugin-jsx-a11y (all inside eslint-config-next 16) peer up to `^9`. | Flat config is already in place, so this is a version bump once the plugins catch up. |
| `@opentelemetry/api` 1.10 | Held by the override above. | Lift when the OTel JS SDK widens its peer range. |

### Not in scope
- **pnpm 12.23 -> 12.31.** pnpm 10+ switches to the pinned version on its own, so this is a tool bump outside this sweep.
- **Webhook endpoint API version.** It stays as designed: Stripe renders events in the account's default API version,
  and the parse tolerates skew (`throwOnApiVersionMismatch: false`), so the signature stays the trust boundary.

## Consequences
- `dotnet list package --vulnerable --include-transitive` and `pnpm audit` (prod and dev) report nothing.
- Dependabot keeps proposing patches and minors weekly, and the next major PR it opens is genuinely new.
- Stripe's new API version is verified against fakes only. A live sandbox run comes with the live-credentials launch
  gate (PRD Appendix B).
