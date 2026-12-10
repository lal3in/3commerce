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

Rollback = `helm rollback 3commerce` (previous tag; migrations are forward-only, see ADR-0021).

## Storage

| Component | Prod default | Values |
|---|---|---|
| Postgres | external (`postgres.deploy=false`, `externalHost` required) | in-cluster: `postgres.deploy=true` + `postgres.persistence.enabled=true`, `.size`, `.storageClass`, `.existingClaim` |
| RabbitMQ | PVC `rabbitmq-data` | `rabbitmq.persistence.*` |
| Kafka | managed (not deployed) | in-cluster dev only: `kafka.persistence.*` |
| Attachments (Catalog, Support) | PVCs `<svc>-objects` at `/data/object-store` | `objectStore.persistence.*` |

Dev/kind keeps emptyDir (fast, disposable). Backups: `docs/runbooks/backup-restore.md`.
