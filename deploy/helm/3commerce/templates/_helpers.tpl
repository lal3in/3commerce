{{- define "3commerce.labels" -}}
app.kubernetes.io/part-of: 3commerce
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version }}
{{- end -}}

{{- /* image ref (audit C2): takes a dict {root, name}. [{registry}/]{repoPrefix}/{name}:{tag}, or ...@{digest} when
       image.digests.<name> is set (a digest wins over the tag). Outside Development the tag must be an explicit release
       tag (the commit SHA of ADR-0064): `local`/empty fails the render, so a prod install can never run unpinned local
       images. A digest for the image satisfies the guard. */ -}}
{{- define "3commerce.image" -}}
{{- $v := .root.Values.image -}}
{{- $digest := index (default dict $v.digests) .name | default "" -}}
{{- if and (ne .root.Values.environment "Development") (not $digest) (or (empty $v.tag) (eq (toString $v.tag) "local")) -}}
{{- fail (printf "image.tag is %q: outside Development the release tag (the commit SHA, ADR-0064) is required — helm upgrade --install ... --set image.tag=<sha> (or pin image.digests.%s)" (toString $v.tag) .name) -}}
{{- end -}}
{{- $base := printf "%s/%s" $v.repoPrefix .name -}}
{{- if $v.registry -}}{{- $base = printf "%s/%s" (trimSuffix "/" $v.registry) $base -}}{{- end -}}
{{- if $digest -}}{{ $base }}@{{ $digest }}{{- else -}}{{ $base }}:{{ $v.tag }}{{- end -}}
{{- end -}}

{{- /* imagePullSecrets for pods running our own images (registry credentials, audit C2). Empty by default. Root context. */ -}}
{{- define "3commerce.pullSecrets" -}}
{{- with .Values.image.pullSecrets }}
imagePullSecrets:
{{- range . }}
  - name: {{ if kindIs "map" . }}{{ .name }}{{ else }}{{ . }}{{ end }}
{{- end }}
{{- end }}
{{- end -}}

{{- /* Data volume for a stateful pod (audit C2): the PVC when `persistence.enabled`, else emptyDir (dev/kind only —
       data dies with the pod). Takes {p: <persistence values>, claim: <default claim name>}. */ -}}
{{- define "3commerce.dataVolume" -}}
{{- if .p.enabled }}
persistentVolumeClaim:
  claimName: {{ default .claim .p.existingClaim }}
{{- else }}
emptyDir: {}
{{- end }}
{{- end -}}

{{- /* The PVC itself (skipped when `existingClaim` names one). Takes {root, p, claim}. */ -}}
{{- define "3commerce.dataPvc" -}}
{{- if and .p.enabled (not .p.existingClaim) }}
---
apiVersion: v1
kind: PersistentVolumeClaim
metadata:
  name: {{ .claim }}
  labels:
    {{- include "3commerce.labels" .root | nindent 4 }}
spec:
  accessModes: ["ReadWriteOnce"]
  {{- with .p.storageClass }}
  storageClassName: {{ . | quote }}
  {{- end }}
  resources:
    requests:
      storage: {{ .p.size }}
{{- end }}
{{- end -}}

{{- /* DB connection string for a service (dev creds from init SQL) — the migrate initContainer's. The app pods read
       theirs from appsettings.Container.json (USE_CONTAINER_CONFIG). Both carry the per-service pool budget
       (Maximum Pool Size=16, ADR-0087): 14 DBs x 16 = 224 of max_connections=300 (infra.yaml). */ -}}
{{- define "3commerce.conn" -}}
Host=postgres;Port=5432;Database={{ . }}_db;Username={{ . }}_svc;Password={{ . }}_dev;Maximum Pool Size=16
{{- end -}}

{{- /* Release identity (ADR-0064): the deployment environment on every OTel resource. Takes the root context. */ -}}
{{- define "3commerce.otelResourceEnv" -}}
- name: OTEL_RESOURCE_ATTRIBUTES
  value: {{ printf "deployment.environment.name=%s" .Values.deploymentEnvironment | quote }}
{{- end -}}

{{- /* OTLP export (ADR-0065, audit P0-5): every .NET process pushes to the in-chart collector, which owns the
       backend endpoints, tenant header and auth. `observability.otlp.headersSecret` names a Secret holding
       OTEL_EXPORTER_OTLP_HEADERS, only for a collector that demands auth from its clients (empty by default — the
       collector is cluster-internal). Takes the root context; renders nothing when observability is off. */ -}}
{{- define "3commerce.otlpEnv" -}}
{{- if .Values.observability.enabled }}
- name: OTEL_EXPORTER_OTLP_ENDPOINT
  value: {{ .Values.observability.otlp.endpoint | quote }}
{{- with .Values.observability.otlp.headersSecret }}
- name: OTEL_EXPORTER_OTLP_HEADERS
  valueFrom:
    secretKeyRef:
      name: {{ . }}
      key: OTEL_EXPORTER_OTLP_HEADERS
{{- end }}
{{- end }}
{{- end -}}

{{- /* Error inbox (ADR-0067): SENTRY_DSN from `errorTracking.dsnSecret` (key `backend` for every .NET process,
       `storefront` for the storefront). `optional: true`, so a missing Secret or key leaves error tracking OFF rather
       than failing the pod. Renders nothing when no Secret is named. Takes a dict {root, key}. */ -}}
{{- define "3commerce.errorTrackingEnv" -}}
{{- with .root.Values.errorTracking.dsnSecret }}
- name: SENTRY_DSN
  valueFrom:
    secretKeyRef:
      name: {{ . }}
      key: {{ $.key }}
      optional: true
{{- end }}
{{- end -}}

{{- /* Continuous profiling (ADR-0068): turns ON the Pyroscope .NET profiler every .NET image carries (inert until these
       are set). Linux-only native CLR profiler; LD_PRELOAD loads its API wrapper (same file name on arm64). Labels: the
       deployment environment (service_name comes from the image's PYROSCOPE_APPLICATION_NAME = OTel service.name).
       Renders nothing when profiling is off. Takes the root context. */ -}}
{{- define "3commerce.profilingEnv" -}}
{{- with .Values.profiling }}
{{- if .enabled }}
- name: CORECLR_ENABLE_PROFILING
  value: "1"
- name: LD_PRELOAD
  value: /pyroscope/Pyroscope.Linux.ApiWrapper.x64.so
- name: PYROSCOPE_PROFILING_ENABLED
  value: "true"
- name: PYROSCOPE_SERVER_ADDRESS
  value: {{ .serverAddress | quote }}
{{- with .tenant }}
- name: PYROSCOPE_TENANT_ID
  value: {{ . | quote }}
{{- end }}
- name: PYROSCOPE_LABELS
  value: {{ printf "deployment_environment_name:%s" $.Values.deploymentEnvironment | quote }}
- name: PYROSCOPE_PROFILING_CPU_ENABLED
  value: {{ .types.cpu | quote }}
- name: PYROSCOPE_PROFILING_WALLTIME_ENABLED
  value: {{ .types.walltime | quote }}
- name: PYROSCOPE_PROFILING_ALLOCATION_ENABLED
  value: {{ .types.allocation | quote }}
- name: PYROSCOPE_PROFILING_LOCK_ENABLED
  value: {{ .types.lock | quote }}
- name: PYROSCOPE_PROFILING_EXCEPTION_ENABLED
  value: {{ .types.exception | quote }}
{{- end }}
{{- end }}
{{- end -}}

{{- /* Client-IP signing key (ADR-0081): the storefront signs each shopper's address for the gateway's rate limiter, and the
       Admin / Supplier Portal sign-in does the same per operator; the gateway verifies. Outside Development it comes from
       the deploy Secret (key ClientIp__SigningKey, deploy/helm/make-secret.sh; optional, so an older Secret only turns
       signing off). In Development the .NET hosts default to the committed dev key themselves, and the storefront gets
       the same one from values (clientIp.devSigningKey). Takes dict "root" and "name" (the env var to set). */ -}}
{{- define "3commerce.clientIpKeyEnv" -}}
{{- if and (ne .root.Values.environment "Development") .root.Values.secret.name }}
- name: {{ .name }}
  valueFrom:
    secretKeyRef:
      name: {{ .root.Values.secret.name }}
      key: ClientIp__SigningKey
      optional: true
{{- else if and (eq .root.Values.environment "Development") (eq .name "CLIENT_IP_SIGNING_KEY") }}
- name: CLIENT_IP_SIGNING_KEY
  value: {{ .root.Values.clientIp.devSigningKey | quote }}
{{- end }}
{{- end -}}
