import { test, expect, request as pwRequest } from "../e2e-support/fixtures";
import { driveCheckout, reachable } from "./portal-helpers";

/**
 * LGTM observability portal verification: the always-on local stack (compose `observability`
 * profile) must be up AND ingesting REAL service telemetry, not just answering health checks.
 *  - Grafana (:3001): /api/health ok, and the provisioned prometheus/loki/tempo/mimir datasources exist.
 *  - The provisioned dashboards exist AND their panel queries return data — a dashboard that loads
 *    but shows "No data" is the failure mode this suite exists to catch (a dangling `${DS_PROMETHEUS}`
 *    datasource uid emptied every RED panel while every health check stayed green).
 *  - Loki (:3100) / Tempo (:3200) / Mimir (:9009): /ready.
 *  - After a real guest checkout through the gateway, Loki holds log lines labelled with the
 *    bare-run services' service_name and Tempo search finds traces rooted in those services —
 *    proof the OTLP pipeline (service → collector → backend) carries the flow just driven.
 *  - The SLO dashboard (ADR-0029) is among them, and the deploy markers (ADR-0069) — an annotation query on a new
 *    service.version appearing — are provisioned on the Mimir dashboards and mark the running services' start.
 * Each test skips cleanly when its portal (or the stack) isn't running — CI-safe.
 */
const GRAFANA = "http://localhost:3001";
const LOKI = "http://localhost:3100";
const TEMPO = "http://localhost:3200";
const MIMIR = "http://localhost:9009";

const GRAFANA_AUTH = { authorization: `Basic ${Buffer.from("admin:admin").toString("base64")}` };

// Every dashboard provisioned under deploy/observability/grafana/provisioning/dashboards.
const DASHBOARD_UIDS = [
  "3commerce-services-red",
  "3commerce-slo", // ADR-0029 SLOs + error-budget burn (ADR-0069)
  "3commerce-logs-overview",
  "3commerce-traces-overview",
];

// Dashboards that carry the deploy-marker annotation (ADR-0069): a new service.version starting = one marker.
const DEPLOY_MARKER_DASHBOARDS = ["3commerce-services-red", "3commerce-slo", "3commerce-dotnet-runtime", "3commerce-dotnet-db", "3commerce-dotnet-messaging"];

// Panels whose emptiness is a healthy stack, not a broken dashboard: they only plot failures.
// For these the query must still EXECUTE (datasource wired, expression parses) — that is what the
// `${DS_PROMETHEUS}` regression broke — but zero series is an acceptable result.
const FAILURE_ONLY_PANEL = /error|failed|5xx/i;

type PanelTarget = { refId: string; expr?: string; query?: string; limit?: number; queryType?: string };
type Panel = { id: number; title: string; datasource: { type: string; uid: string }; targets?: PanelTarget[] };

// The bare-run manifest names (scripts/lib/services.sh == AddServiceTelemetry service names).
const REAL_SERVICES = /^(gateway|identity|catalog|ordering|payments|fulfillment|support|entity|marketing|pricing|audit|workflow|entitlement|usage|notifications)$/;

test.describe("Observability portals ingest real service telemetry", () => {
  test("Grafana is healthy with the LGTM datasources provisioned", async () => {
    test.skip(!(await reachable(`${GRAFANA}/api/health`)), "Grafana not running");

    const ctx = await pwRequest.newContext();
    try {
      const health = await ctx.get(`${GRAFANA}/api/health`);
      expect(health.ok()).toBe(true);
      expect(((await health.json()) as { database: string }).database).toBe("ok");

      // Dev creds (admin/admin) — the provisioned datasource uids Mission Control deep-links to.
      const ds = await ctx.get(`${GRAFANA}/api/datasources`, {
        headers: { authorization: `Basic ${Buffer.from("admin:admin").toString("base64")}` },
      });
      expect(ds.ok()).toBe(true);
      const uids = ((await ds.json()) as Array<{ uid: string }>).map((d) => d.uid);
      for (const uid of ["prometheus", "loki", "tempo", "mimir"]) expect(uids).toContain(uid);
    } finally {
      await ctx.dispose();
    }
  });

  test("Loki, Tempo and Mimir all report ready", async () => {
    test.setTimeout(300_000);
    // One reachable backend is proof the profile is up — then ALL three must be ready.
    const up = await Promise.all([reachable(`${LOKI}/ready`), reachable(`${TEMPO}/ready`), reachable(`${MIMIR}/ready`)]);
    test.skip(!up.some(Boolean), "LGTM stack not running");

    // Readiness is an EVENTUAL state: these backends keep warming up after their containers start, so a
    // single-shot 200 check failed whenever the suite began right after bring-up. Poll each (bounded) —
    // a backend that never becomes ready still fails, with its last status in the message.
    const ctx = await pwRequest.newContext();
    try {
      for (const url of [`${LOKI}/ready`, `${TEMPO}/ready`, `${MIMIR}/ready`]) {
        await expect
          .poll(async () => (await ctx.get(url).catch(() => null))?.status() ?? 0, {
            message: `${url} should become ready`,
            timeout: 90_000,
            intervals: [1_000, 2_000, 5_000],
          })
          .toBe(200);
      }
    } finally {
      await ctx.dispose();
    }
  });

  test("a real checkout lands real-service logs in Loki and traces in Tempo", async () => {
    test.skip(!(await reachable(`${LOKI}/ready`)) || !(await reachable(`${TEMPO}/ready`)), "LGTM stack not running");
    // A demo-store checkout is the traffic under test; with no demo store (import-only stack) skip, but a
    // failing checkout on a seeded stack throws and fails this test (it used to hide as a skip).
    const drive = await driveCheckout();
    if (!drive.ok) test.skip(true, `Loki/Tempo after a real checkout: ${drive.skip}`);

    const ctx = await pwRequest.newContext();
    try {
      // Loki: services export logs over OTLP with service.name promoted to the service_name
      // stream label. Poll — the OTel batch exporter + collector flush add a few seconds of lag.
      // query_range with EXPLICIT client-side bounds, not an instant query: instant queries
      // evaluate ranges against the server's clock, and the Docker Desktop VM clock can drift
      // minutes from the host after a sleep/reboot — enough to empty a relative window.
      const lokiQuery = `sum by (service_name) (count_over_time({service_name=~".+"}[15m]))`;
      await expect
        .poll(
          async () => {
            const end = BigInt(Date.now()) * 1_000_000n;
            const start = end - 900n * 1_000_000_000n;
            const res = await ctx.get(
              `${LOKI}/loki/api/v1/query_range?query=${encodeURIComponent(lokiQuery)}&start=${start}&end=${end}&step=900s`,
            );
            if (!res.ok()) return [];
            const body = (await res.json()) as { data?: { result?: Array<{ metric: { service_name?: string } }> } };
            return (body.data?.result ?? []).map((r) => r.metric.service_name ?? "").filter((n) => REAL_SERVICES.test(n));
          },
          { message: "Loki should hold log lines from real bare-run services", timeout: 60_000 },
        )
        .not.toHaveLength(0);

      // Tempo: search the last 15 minutes for traces rooted in a real service.
      await expect
        .poll(
          async () => {
            const end = Math.floor(Date.now() / 1000);
            const res = await ctx.get(`${TEMPO}/api/search?limit=50&start=${end - 900}&end=${end}`);
            if (!res.ok()) return [];
            const body = (await res.json()) as { traces?: Array<{ rootServiceName?: string }> };
            return (body.traces ?? []).map((t) => t.rootServiceName ?? "").filter((n) => REAL_SERVICES.test(n));
          },
          { message: "Tempo search should find traces from real bare-run services", timeout: 60_000 },
        )
        .not.toHaveLength(0);
    } finally {
      await ctx.dispose();
    }
  });

  test("every provisioned dashboard panel returns data", async () => {
    // The per-panel poll budget (60 s) must be able to ride out a backend restart (a Loki OOM-kill + WAL replay
    // takes 30-40 s, during which Grafana answers 400 for its panels), and the panels run one after another — so
    // the test's own budget has to cover the whole walk, not the 60 s default that one slow panel used up.
    test.setTimeout(300_000);
    test.skip(!(await reachable(`${GRAFANA}/api/health`)), "Grafana not running");
    const drive = await driveCheckout();
    if (!drive.ok) test.skip(true, `dashboard panels after a real checkout: ${drive.skip}`);

    const ctx = await pwRequest.newContext({ extraHTTPHeaders: GRAFANA_AUTH });
    try {
      for (const uid of DASHBOARD_UIDS) {
        const res = await ctx.get(`${GRAFANA}/api/dashboards/uid/${uid}`);
        expect(res.ok(), `dashboard ${uid} should be provisioned`).toBe(true);
        const dash = ((await res.json()) as { dashboard: { panels: Panel[] } }).dashboard;
        expect(dash.panels.length, `${uid} should have panels`).toBeGreaterThan(0);

        for (const panel of dash.panels) {
          for (const target of panel.targets ?? []) {
            const label = `${uid} / ${panel.title}`;
            // `$service` etc. are dashboard variables Grafana interpolates in the browser; the
            // API takes the raw expression, so widen them to "match anything" here.
            const expr = (target.expr ?? target.query ?? "").replace(/\$\w+/g, ".+");
            const mustHaveData = !FAILURE_ONLY_PANEL.test(panel.title);

            try {
              await expect
                .poll(async () => queryPanel(ctx, panel, target, expr), {
                  message: `${label} should return data`,
                  timeout: 60_000,
                })
                .toBeGreaterThanOrEqual(mustHaveData ? 1 : 0);
            } catch (e) {
              // A bare "Received: -1" says nothing — name WHY the query failed (e.g. Grafana's "dial tcp: lookup loki").
              throw new Error(`${(e as Error).message}\n  last query failure: ${lastQueryFailure}`);
            }
          }
        }
      }
    } finally {
      await ctx.dispose();
    }
  });

  test("deploy markers: every Mimir dashboard marks a new service.version, and the running services have one", async () => {
    test.skip(!(await reachable(`${GRAFANA}/api/health`)), "Grafana not running");

    const ctx = await pwRequest.newContext({ extraHTTPHeaders: GRAFANA_AUTH });
    try {
      let marker: { expr: string; datasource: { type: string; uid: string } } | undefined;
      for (const uid of DEPLOY_MARKER_DASHBOARDS) {
        const res = await ctx.get(`${GRAFANA}/api/dashboards/uid/${uid}`);
        expect(res.ok(), `dashboard ${uid} should be provisioned`).toBe(true);
        const dash = (await res.json()) as {
          dashboard: { annotations?: { list?: Array<{ name: string; expr?: string; enable?: boolean; datasource?: { type: string; uid: string } }> } };
        };
        const deploys = (dash.dashboard.annotations?.list ?? []).find((a) => /^Deploys/.test(a.name));
        expect(deploys, `${uid} should carry the Deploys annotation`).toBeTruthy();
        expect(deploys!.enable, `${uid}: Deploys annotation enabled`).toBe(true);
        expect(deploys!.datasource?.uid).toBe("mimir");
        // One definition: every dashboard carries the same query.
        if (marker) expect(deploys!.expr).toBe(marker.expr);
        marker = { expr: deploys!.expr ?? "", datasource: deploys!.datasource! };
      }

      // Run the marker query the way Grafana does (range, 1-minute step) over the last 24 h: the services of this
      // stack started inside that window (a fresh boot, or dev-up), so each has a marker for its running version.
      const nowMs = Date.now();
      const res = await ctx.post(`${GRAFANA}/api/ds/query`, {
        data: {
          from: String(nowMs - 24 * 3600 * 1000),
          to: String(nowMs),
          queries: [{ refId: "Anno", expr: marker!.expr, datasource: marker!.datasource, range: true, instant: false, intervalMs: 60_000, interval: "1m", maxDataPoints: 1440 }],
        },
      });
      expect(res.ok(), "the marker query should execute").toBe(true);
      const body = (await res.json()) as {
        results?: Record<string, { error?: string; frames?: Array<{ schema?: { fields?: Array<{ labels?: Record<string, string> }> } }> }>;
      };
      expect(body.results?.Anno?.error, "marker query error").toBeUndefined();
      const marked = (body.results?.Anno?.frames ?? [])
        .map((f) => f.schema?.fields?.find((x) => x.labels)?.labels ?? {})
        .filter((l) => REAL_SERVICES.test(l.service_name ?? "") && (l.service_version ?? "") !== "");
      test.skip(marked.length === 0, "no .NET service started in the last 24 h on this stack — nothing to mark");
      // Markers carry the ADR-0064 identity the annotation text shows.
      for (const l of marked) expect(l.service_version).toMatch(/^\d+\.\d+\.\d+\+[0-9a-f]{7}/);
      expect(new Set(marked.map((l) => l.service_name)).size).toBeGreaterThan(3);
    } finally {
      await ctx.dispose();
    }
  });
});

// Why the last queryPanel call returned -1, appended to the poll's failure so the cause is in the report.
let lastQueryFailure = "none";

/**
 * Run one panel target the way Grafana itself would and return the row count (-1 on a failed
 * query, so a broken datasource/expression can never satisfy even the "may be empty" panels).
 * Time bounds are always explicit and CLIENT-side: the Docker Desktop VM clock drifts from the
 * host after sleep/reboot, and a relative window evaluated against the server clock comes back
 * silently empty.
 */
async function queryPanel(
  ctx: Awaited<ReturnType<typeof pwRequest.newContext>>,
  panel: Panel,
  target: PanelTarget,
  expr: string,
): Promise<number> {
  const nowMs = Date.now();
  const fromMs = nowMs - 30 * 60 * 1000;

  // Tempo's TraceQL search runs in the Grafana FRONTEND — the backend plugin rejects the
  // `traceql` query type — so exercise these panels through the datasource proxy to Tempo's
  // search API, which is the same request the browser ends up making.
  if (panel.datasource.type === "tempo") {
    const params = new URLSearchParams({
      q: expr,
      limit: String(target.limit ?? 20),
      start: String(Math.floor(fromMs / 1000)),
      end: String(Math.floor(nowMs / 1000)),
    });
    const res = await ctx.get(`${GRAFANA}/api/datasources/proxy/uid/${panel.datasource.uid}/api/search?${params}`);
    if (!res.ok()) return -1;
    return ((await res.json()) as { traces?: unknown[] }).traces?.length ?? 0;
  }

  const query: Record<string, unknown> = {
    ...target,
    expr,
    datasource: panel.datasource,
    intervalMs: 60_000,
    maxDataPoints: 200,
    ...(panel.datasource.type === "prometheus" ? { range: true, instant: false } : { queryType: "range" }),
  };
  const res = await ctx.post(`${GRAFANA}/api/ds/query`, {
    data: { from: String(fromMs), to: String(nowMs), queries: [query] },
  });
  if (!res.ok()) {
    lastQueryFailure = `HTTP ${res.status()} ${(await res.text()).slice(0, 300)}`;
    return -1;
  }
  const body = (await res.json()) as {
    results?: Record<string, { error?: string; frames?: Array<{ data?: { values?: unknown[][] } }> }>;
  };
  const result = body.results?.[target.refId];
  if (!result || result.error) {
    lastQueryFailure = result?.error ?? "no result for the refId";
    return -1;
  }
  return (result.frames ?? []).reduce((rows, f) => rows + (f.data?.values?.[0]?.length ?? 0), 0);
}
