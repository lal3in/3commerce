# ADR-0088: The Helm prod path is deployable: pinned images, durable storage

- **Status:** Accepted — implemented
- **Date:** 2026-12-11
- **Amends:** [ADR-0021](0021-containerized-launch.md) (Helm), [ADR-0064](0064-release-identity-on-telemetry.md) (release SHA), [ADR-0086](0086-backup-restore-and-dr.md) (object-store gap)

## Context

Audit ops findings 2 and 3: `image.tag=local` with `IfNotPresent` and no override in `values-prod.yaml` rendered `3commerce/*:local` for production; the in-cluster Postgres kept its data on `emptyDir` and `postgres.deploy` defaulted to true in prod; RabbitMQ/Kafka were emptyDir too; and Catalog/Support attachments (`LocalFileObjectStore`, `Storage:RootPath`) lived on the container filesystem.

## Decision

- **Images.** `image.registry` (optional) + `image.repoPrefix` + `image.tag`, optional per-image `image.digests.<name>` (wins over the tag), `image.pullSecrets` (empty by default). Outside `environment: Development` the `3commerce.image` helper **fails the render** when the tag is empty or `local` (unless a digest pins that image); `values-prod.yaml` leaves the tag empty, so prod needs `--set image.tag=<release commit SHA>` (the SHA ADR-0064 stamps into the images). Dev/kind keeps `local`.
- **Owner decision D6 (2026-12-11): build only, no push.** CI keeps building images (the docker matrix and kind-deploy already pass `GIT_SHA`); there is NO registry login or push job. The registry is chosen when a cluster exists; the chart is ready for it (`image.registry`, `pullSecrets`).
- **Postgres.** Prod is external: `values-prod.yaml` sets `postgres.deploy=false` and the chart **fails without `postgres.externalHost`**. In-cluster Postgres gets `postgres.persistence` (`enabled`, `size`, `storageClass`, `existingClaim`; PVC `postgres-data`, Deployment strategy Recreate). Default stays emptyDir for dev/kind so kind-deploy stays fast.
- **RabbitMQ / Kafka.** Same `persistence` block (`rabbitmq-data` at `/var/lib/rabbitmq`, `kafka-data` at `/bitnami/kafka`); prod enables RabbitMQ persistence. Kafka in-cluster remains dev-only (prod: managed Kafka).
- **Object store.** `objectStore.persistence` gives Catalog and Support each a PVC (`<svc>-objects`) mounted at `/data/object-store`, with `Storage__RootPath` pointing at it; enabled in prod. Backup: CSI VolumeSnapshots of those PVCs, or `scripts/db-backup.sh --objects` from a host/Job that mounts them; the launch alternative is a bucket-backed `IObjectStore` (not built). The C1 CronJob does not archive these volumes.
- **CI.** kind-deploy "Lint + static validate" renders prod with a fake tag + host, asserts the render FAILS without a tag, with `local`, and without `externalHost`, and kubeconform-validates registry/pull-secret and in-cluster persistent variants.

## Consequences

- A prod `helm install` without `--set image.tag=… --set postgres.externalHost=…` is refused instead of silently running unpinned local images on ephemeral storage. Deploy steps: `docs/ops/helm-deploy.md`.
- Per-service DB passwords in the chart's connection strings are still the dev ones (out of scope here).
- RWO PVCs force Recreate rollouts (brief downtime) for those pods; acceptable at replicas: 1.
