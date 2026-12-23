# Helm deploy: images, tags and storage (ADR-0088)

Images are **built in CI but not pushed anywhere yet** (owner decision D6, 2026-12-11); choose a registry when a cluster exists. The chart is ready for it.

## Image tags

Every image is `[image.registry/]image.repoPrefix/<name>:<image.tag>`, e.g. `ghcr.io/acme/3commerce/gateway:<sha>`. Tags are the release commit SHA stamped by `scripts/build-images.sh` / `scripts/lib/release.sh` (ADR-0064; the image's `org.opencontainers.image.revision` label carries it).

- Dev/kind: `tag: local` (CI builds, `kind load`s).
- Anything outside `environment: Development`: the render **fails** unless `image.tag` is set to something other than `local`, or each image is pinned in `image.digests.<name>`.

```bash
# build + tag with the SHA (and tag/push to your registry once one exists), then:
helm upgrade --install 3commerce deploy/helm/3commerce -f deploy/helm/3commerce/values-prod.yaml \
  --set image.tag=$(git rev-parse HEAD) \
  --set image.registry=<registry/owner> \
  --set 'image.pullSecrets[0]=<docker-registry Secret>' \
  --set postgres.externalHost=<managed-postgres-host>
```

Create the secrets first (`deploy/helm/make-secret.sh --db 3commerce-secrets | kubectl apply -f -`; see `docs/ops/secrets.md`).
Outside Development the render **fails** without the tag, `postgres.externalHost` and `database.passwordsSecret` (per-service DB
passwords; the committed `_dev` ones never run in prod) and `rabbitmq.credentialsSecret` (the broker account, `3commerce-rabbitmq`, emitted by `make-secret.sh`; never guest/guest).
`values-prod.yaml` also turns on `networkPolicy.enabled` (ingress default-deny + allow-lists, ADR-0099; needs a CNI that enforces NetworkPolicy, and `networkPolicy.observabilityNamespace` names where an external Grafana lives). A broker whose PVC already holds the guest user keeps it: `kubectl exec deploy/rabbitmq -- rabbitmqctl add_user <u> <p>; … set_permissions -p / <u> '.*' '.*' '.*'; … delete_user guest`.

**Rollback: `docs/runbooks/rollback.md`** (Helm, compose, git, forward-only migrations, new required secrets, checklist).

## Pod hardening (ADR-0090)

- **Probes**: every service/portal/gateway has a `startupProbe` (budget 5 s x 60 = 300 s, covers the bus wait of ADR-0061), a
  `livenessProbe` on `/health/live` (dependency-free: a database outage never restart-loops pods) and a `readinessProbe`
  on `/health/ready`. The storefront's liveness is a TCP check. The notifications worker has no HTTP port. Tune: `probes.*`.
- **Resources**: `resources` (requests cpu 100m / memory 256Mi, memory limit 768Mi, no CPU limit) with per-Deployment overrides in
  `serviceResources.<name>` (catalog 1280Mi, ordering/payments 1Gi, storefront 1280Mi, ...), sized from measured resident sets.
  values-dev shrinks the floor for the 2-core kind runner.
- **Replicas** stay 1. `--set replicas.<name>=N` scales one; PodDisruptionBudgets (`pdb.*`, minAvailable 1) render only for
  Deployments with more than one replica; HorizontalPodAutoscalers only for `autoscaling.targets` with `autoscaling.enabled=true`.
  Catalog/Support cannot exceed 1 while their object store is a ReadWriteOnce PVC (the render refuses it); Admin needs session
  affinity first (Blazor circuits).
- **Rollout**: `RollingUpdate` (maxSurge 1, maxUnavailable 0; `Recreate` for the PVC-backed ones). The old+new pod overlap cannot
  double-fire a scheduled job: `JobExecutor` takes a per-job Postgres advisory lock.

## Storage

| Component | Prod default | Values |
|---|---|---|
| Postgres | external (`postgres.deploy=false`, `externalHost` required) | in-cluster: `postgres.deploy=true` + `postgres.persistence.enabled=true`, `.size`, `.storageClass`, `.existingClaim` |
| RabbitMQ | PVC `rabbitmq-data` | `rabbitmq.persistence.*` |
| Kafka | managed (not deployed) | in-cluster dev only: `kafka.persistence.*` |
| Attachments (Catalog, Support) | PVCs `<svc>-objects` at `/data/object-store` | `objectStore.persistence.*` |

Dev/kind keeps emptyDir (fast, disposable). Backups: `docs/runbooks/backup-restore.md`.
