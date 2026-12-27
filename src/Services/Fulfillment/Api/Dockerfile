# syntax=docker/dockerfile:1
# Build context must be the repo root (central package management lives there):
#   docker build -f src/Services/Fulfillment/Api/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
# Release identity (ADR-0064): GIT_SHA (an env var here) -> SourceRevisionId via Directory.Build.props and
# VERSION -> -p:Version, so the InformationalVersion the service reads at startup is <VERSION>+<GIT_SHA>.
ARG GIT_SHA=""
ARG VERSION=""
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked dotnet publish src/Services/Fulfillment/Api/3commerce.Fulfillment.Api.csproj -c Release -o /app ${VERSION:+-p:Version=$VERSION}

# Continuous profiling (ADR-0068): the Pyroscope .NET profiler — a native CLR profiler, Linux only (x86_64 + aarch64,
# glibc). Pinned release + SHA-256 per architecture; debug info stripped (185 MB -> ~16 MB). This stage is identical in
# every .NET Dockerfile and its output is copied right above the app, so the layer is shared by all images. The image
# only CARRIES the profiler: it loads only when the deployment sets CORECLR_ENABLE_PROFILING=1 + LD_PRELOAD (Helm
# profiling.enabled, deploy/.env.dev).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS profiler
ARG TARGETARCH
RUN set -eu; \
    case "${TARGETARCH:-amd64}" in \
      arm64) arch=aarch64; sum=af9c1b901c85cdbdce0f4f722f80f712198356bf6ce2a4103a6cff5656f3cd89 ;; \
      *)     arch=x86_64;  sum=9a270fb9479e41f14718f6c73ad5f68234f024f5de710f29928f4e25d1435a2e ;; \
    esac; \
    for i in 1 2 3 4 5; do apt-get -o Acquire::Retries=5 update && break; rm -rf /var/lib/apt/lists/*; sleep 10; done; \
    apt-get -o Acquire::Retries=5 install -y --no-install-recommends binutils && rm -rf /var/lib/apt/lists/*; \
    curl -fsSL --retry 6 --retry-all-errors --retry-delay 5 --http1.1 -o /tmp/pyroscope.tgz \
      "https://github.com/grafana/pyroscope-dotnet/releases/download/pyroscope-1.6.3/pyroscope.1.6.3-glibc-${arch}.tar.gz"; \
    echo "${sum}  /tmp/pyroscope.tgz" | sha256sum -c -; \
    mkdir -p /pyroscope && tar xzf /tmp/pyroscope.tgz -C /pyroscope && rm /tmp/pyroscope.tgz; \
    strip --strip-debug /pyroscope/Pyroscope.Profiler.Native.so

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=profiler /pyroscope /pyroscope
ENV CORECLR_PROFILER={BD1A650D-AC5D-4896-B64F-D6FA25D6B26A} \
    CORECLR_PROFILER_PATH=/pyroscope/Pyroscope.Profiler.Native.so \
    PYROSCOPE_PROFILING_LOG_DIR=/tmp/pyroscope
ENV ASPNETCORE_URLS=http://+:8080
WORKDIR /app
COPY --from=build /app .
# OCI image labels (ADR-0064): which commit this image is. Last, so a new SHA never busts the layers above.
ARG GIT_SHA=""
ARG VERSION=""
LABEL org.opencontainers.image.source="https://github.com/lal3in/3commerce" \
      org.opencontainers.image.revision="$GIT_SHA" \
      org.opencontainers.image.version="$VERSION"
# The profiler's application name = the OpenTelemetry service.name, so Tempo spans link to these profiles.
ENV PYROSCOPE_APPLICATION_NAME=fulfillment
ENTRYPOINT ["dotnet", "3commerce.Fulfillment.Api.dll"]
