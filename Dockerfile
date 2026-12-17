# syntax=docker/dockerfile:1.7@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e
# Chiseled JIT serving image variant (-jit / -full); PostGIS-only by default, additional stores via HONUA_STORE_PROFILE=full.
# The default published serving image is Native AOT (docker/Dockerfile.aot).
# Enhanced security: minimal attack surface, non-root user, read-only filesystem

# Base images are digest-pinned for reproducible builds and supply-chain integrity.
# Refresh both digests together by resolving the current manifests behind
# `mcr.microsoft.com/dotnet/sdk:11.0.101-resolute` and `mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute-chiseled-extra`.
# Overrideable via build args so CI can swap in pre-warmed mirrors if MCR throttles.
# These ARG defaults are the single source of truth for the mirrored bases:
# scripts/ci/base-image-mirrors.sh reads them and the nightly `mirror-base-images`
# job mirrors exactly what it prints, so no second digest list needs updating.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101-resolute@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d
ARG DOTNET_ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute-chiseled-extra@sha256:d593c0a912867bbc887bc558ac2dce9bee7d78a37d9be693bec77e45a8a00d33

ARG HONUA_STORE_PROFILE=postgis
ARG HONUA_INCLUDE_SQLSERVER

FROM ${DOTNET_ASPNET_IMAGE} AS chiseled-publisher

# Recut the publisher's Ubuntu slices from the security archive as a complete OS root.
# Keep the pinned .NET payload, but pair the loader, libc and package manifest from
# the same Chisel cut. The native/managed runtime gates below validate the result.
FROM ${DOTNET_SDK_IMAGE} AS chiseled-rootfs
ARG HONUA_STORE_PROFILE
ARG HONUA_INCLUDE_SQLSERVER
WORKDIR /src
SHELL ["/bin/bash", "-o", "pipefail", "-c"]
COPY docker/runtime/cut-rootfs*.sh docker/runtime/apt-update-retry.sh docker/runtime/
# The security pocket indexes Chisel reads (archive for amd64, ports for arm64) are part of
# the cut's cache key, so a registry-cached cut is redone when Ubuntu publishes a security update.
ADD https://archive.ubuntu.com/ubuntu/dists/resolute-security/InRelease /tmp/archive-security.InRelease
ADD https://ports.ubuntu.com/ubuntu-ports/dists/resolute-security/InRelease /tmp/ports-security.InRelease
# hadolint ignore=DL3008
RUN sh docker/runtime/apt-update-retry.sh && apt-get install -y --no-install-recommends curl ca-certificates file && \
    sh docker/runtime/cut-rootfs.sh /rootfs && \
    if [ "${HONUA_INCLUDE_SQLSERVER:-false}" = true ] || { [ "${HONUA_STORE_PROFILE:-postgis}" = full ] && [ "${HONUA_INCLUDE_SQLSERVER:-true}" != false ]; }; then \
      curl -fsSL https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem -o /tmp/rds-ca.pem && \
      echo '90a6f1a7978a1b1b096dca6c57511ca48d3b8cf052f8e704baf358f34ea2f21b  /tmp/rds-ca.pem' | sha256sum -c - && \
      cat /tmp/rds-ca.pem >> /rootfs/etc/ssl/certs/ca-certificates.crt; \
    fi && rm -rf /var/lib/apt/lists/*

FROM scratch AS chiseled-base
COPY --from=chiseled-rootfs /rootfs/ /
COPY --from=chiseled-publisher /usr/share/dotnet/ /usr/share/dotnet/
COPY --from=chiseled-publisher /etc/passwd /etc/passwd
COPY --from=chiseled-publisher /etc/group /etc/group
COPY --from=chiseled-publisher --chown=1654:1654 /home/app/ /home/app/
ENV APP_UID=1654 DOTNET_RUNNING_IN_CONTAINER=true ASPNETCORE_HTTP_PORTS=8080
USER 1654

# Extract restore inputs with their directory structure. Ordinary source edits,
# including JSON content, rerun this inexpensive extraction but leave the
# downstream restore input tree unchanged.
FROM ${DOTNET_SDK_IMAGE} AS restore-inputs
# Bind-mounted context. WORKDIR avoids `cd` (hadolint DL3003) without changing
# the relative paths `find` and `cp --parents` write under /restore-inputs.
WORKDIR /context
RUN --mount=type=bind,target=/context \
    mkdir -p /restore-inputs && \
    find . -type d \( -name bin -o -name obj -o -name .git \) -prune -o \
      -type f \( -name '*.csproj' -o -name '*.fsproj' -o -name '*.vbproj' \
        -o -name '*.props' -o -name '*.targets' \
        -o -name '*.sln' -o -name '*.slnx' -o -name '*.slnf' \
        -o -name '*.config' -o -name '.editorconfig' \
        -o -name 'global.json' -o -name 'packages.lock.json' -o -name 'dotnet-tools.json' \) \
      -exec cp --parents -p '{}' /restore-inputs/ \;

FROM ${DOTNET_SDK_IMAGE} AS build
WORKDIR /src

# Security: Create non-root build user
RUN groupadd --gid 1001 --system builduser && \
    useradd --uid 1001 --gid 1001 --system --no-create-home --shell /usr/sbin/nologin builduser

# Restore sees project/configuration inputs only. The extraction stage tracks
# additions automatically without tying NuGet restore to every source edit.
COPY --from=restore-inputs /restore-inputs/ ./
COPY eng/Honua.BuildProfiles.props eng/
COPY eng/Honua.ProtocolProfiles.props eng/
COPY eng/protocol-profiles.v1.json eng/
COPY eng/Honua.ServerLockFiles.props eng/
COPY eng/nuget-locks/ eng/nuget-locks/
COPY scripts/docker/restore-dotnet-with-github-packages.sh scripts/docker/
COPY scripts/docker/server-lock-args.sh scripts/docker/
COPY scripts/ci/analyzer-baseline/ scripts/ci/analyzer-baseline/

ARG TARGETARCH
ARG HONUA_STORE_PROFILE
ARG HONUA_BUILD_PROFILE=full
ARG HONUA_PROTOCOL_PROFILE=all
ARG HONUA_INCLUDE_AWS=
ARG HONUA_INCLUDE_AZURE=
ARG HONUA_INCLUDE_ORACLE=
ARG HONUA_INCLUDE_SQLSERVER
ARG HONUA_INCLUDE_SNOWFLAKE=

# Restore dependencies.
# SC2086 suppression rationale: EXTRA_MSBUILD_ARGS holds multiple MSBuild flags that must
# word-split into separate `-p:` arguments. Quoting collapses them into a single (invalid) argument.
# hadolint ignore=SC2086
RUN --mount=type=cache,target=/root/.nuget/packages \
    --mount=type=secret,id=github_actor \
    --mount=type=secret,id=github_token \
    case "${TARGETARCH:-amd64}" in \
        amd64) RUNTIME_ID="linux-x64" ;; \
        arm64) RUNTIME_ID="linux-arm64" ;; \
        *) echo "Unsupported TARGETARCH=${TARGETARCH}" && exit 1 ;; \
    esac && \
    MODULE_MSBUILD_ARGS="-p:HonuaStoreProfile=${HONUA_STORE_PROFILE:-postgis} -p:HonuaUbuntuRuntimePublish=true -p:HonuaUseSkiaNoDependencies=true -p:HonuaBuildProfile=${HONUA_BUILD_PROFILE:-full} -p:HonuaProtocolProfile=${HONUA_PROTOCOL_PROFILE:-all}" && \
    if [ -n "${HONUA_INCLUDE_AWS:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeAws=$HONUA_INCLUDE_AWS"; fi && \
    if [ -n "${HONUA_INCLUDE_AZURE:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeAzure=$HONUA_INCLUDE_AZURE"; fi && \
    if [ -n "${HONUA_INCLUDE_ORACLE:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeOracle=$HONUA_INCLUDE_ORACLE"; fi && \
    if [ -n "${HONUA_INCLUDE_SQLSERVER:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeSqlServer=$HONUA_INCLUDE_SQLSERVER"; fi && \
    if [ -n "${HONUA_INCLUDE_SNOWFLAKE:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeSnowflake=$HONUA_INCLUDE_SNOWFLAKE"; fi && \
    LOCK_MSBUILD_ARGS="$(sh scripts/docker/server-lock-args.sh serving)" && \
    EXTRA_MSBUILD_ARGS="-p:RuntimeIdentifier=$RUNTIME_ID -p:HonuaSkipRepoAnalyzers=true -p:RunAnalyzersDuringBuild=false $MODULE_MSBUILD_ARGS $LOCK_MSBUILD_ARGS" && \
    sh scripts/docker/restore-dotnet-with-github-packages.sh src/Honua.Server/Honua.Server.csproj \
      --runtime "$RUNTIME_ID" \
      $EXTRA_MSBUILD_ARGS

# Copy source code
COPY . .

# Build application (JIT variant; Native AOT default is built by docker/Dockerfile.aot).
# SC2086 suppression rationale: EXTRA_MSBUILD_ARGS holds multiple MSBuild flags that must
# word-split into separate `-p:` arguments. Quoting collapses them into a single (invalid) argument.
ARG CONFIGURATION=Release
# Empty VERSION preserves Directory.Build.props for local container builds.
ARG VERSION=
ARG HONUA_GIT_SHA=
# hadolint ignore=SC2086
RUN --mount=type=cache,target=/root/.nuget/packages \
    --mount=type=secret,id=github_actor \
    --mount=type=secret,id=github_token \
    case "${TARGETARCH:-amd64}" in \
        amd64) RUNTIME_ID="linux-x64" ;; \
        arm64) RUNTIME_ID="linux-arm64" ;; \
        *) echo "Unsupported TARGETARCH=${TARGETARCH}" && exit 1 ;; \
    esac && \
    MODULE_MSBUILD_ARGS="-p:HonuaStoreProfile=${HONUA_STORE_PROFILE:-postgis} -p:HonuaUbuntuRuntimePublish=true -p:HonuaUseSkiaNoDependencies=true -p:HonuaBuildProfile=${HONUA_BUILD_PROFILE:-full} -p:HonuaProtocolProfile=${HONUA_PROTOCOL_PROFILE:-all}" && \
    if [ -n "${HONUA_INCLUDE_AWS:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeAws=$HONUA_INCLUDE_AWS"; fi && \
    if [ -n "${HONUA_INCLUDE_AZURE:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeAzure=$HONUA_INCLUDE_AZURE"; fi && \
    if [ -n "${HONUA_INCLUDE_ORACLE:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeOracle=$HONUA_INCLUDE_ORACLE"; fi && \
    if [ -n "${HONUA_INCLUDE_SQLSERVER:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeSqlServer=$HONUA_INCLUDE_SQLSERVER"; fi && \
    if [ -n "${HONUA_INCLUDE_SNOWFLAKE:-}" ]; then MODULE_MSBUILD_ARGS="$MODULE_MSBUILD_ARGS -p:HonuaIncludeSnowflake=$HONUA_INCLUDE_SNOWFLAKE"; fi && \
    LOCK_MSBUILD_ARGS="$(sh scripts/docker/server-lock-args.sh serving)" && \
    EXTRA_MSBUILD_ARGS="-p:RuntimeIdentifier=$RUNTIME_ID -p:HonuaSkipRepoAnalyzers=true -p:RunAnalyzersDuringBuild=false $MODULE_MSBUILD_ARGS $LOCK_MSBUILD_ARGS" && \
    sh scripts/docker/restore-dotnet-with-github-packages.sh src/Honua.Server/Honua.Server.csproj \
      --runtime "$RUNTIME_ID" \
      $EXTRA_MSBUILD_ARGS && \
    dotnet publish src/Honua.Server/Honua.Server.csproj \
      ${VERSION:+-p:Version="$VERSION"} \
      ${VERSION:+-p:InformationalVersion="$VERSION$(if [ -n "$HONUA_GIT_SHA" ]; then printf '+%.7s' "$HONUA_GIT_SHA"; fi)"} \
      ${VERSION:+-p:IncludeSourceRevisionInInformationalVersion=false} \
      --configuration "$CONFIGURATION" \
      --runtime "$RUNTIME_ID" \
      --no-restore \
      --self-contained false \
      --output /app \
      -p:PublishAot=false \
      -p:DebugType=None \
      -p:DebugSymbols=false \
      $EXTRA_MSBUILD_ARGS && \
    rm -rf /app/wwwroot/admin && \
    find /app -type f \( -name '*.pdb' -o -name '*.dbg' -o -name '*.resources.dll' \) -delete

RUN mkdir -p /store-evidence && \
    cp src/Honua.Server/obj/project.assets.json /store-evidence/ && \
    find src/Honua.Server/obj -name '*.ilc.rsp' -type f -exec cp {} /store-evidence/ \;

FROM scratch AS store-evidence
COPY --from=build /store-evidence/ /

# Export a managed probe for execution inside the final JIT runtime; never ship it.
FROM ${DOTNET_SDK_IMAGE} AS runtime-probe-build
WORKDIR /probe
COPY docker/runtime/probe/ ./
RUN dotnet publish RuntimeProbe.csproj -c Release -o /out -p:NuGetAudit=false

FROM scratch AS runtime-probe
COPY --from=runtime-probe-build /out/ /

FROM ${DOTNET_SDK_IMAGE} AS runtime-assets
WORKDIR /src
COPY docker/runtime/ docker/runtime/
COPY --from=chiseled-base / /runtime-root/
# hadolint ignore=DL3008
RUN sh docker/runtime/apt-update-retry.sh && \
    DEBIAN_FRONTEND=noninteractive apt-get upgrade -y --no-install-recommends && \
    apt-get install -y --no-install-recommends gcc libc6-dev libatomic1 libgssapi-krb5-2 fonts-dejavu-core && \
    sh docker/runtime/stage-runtime.sh /runtime-root /runtime-additions && \
    rm -rf /var/lib/apt/lists/*
COPY --from=build /app /runtime-root/app
RUN sh docker/runtime/verify-native.sh /runtime-root /app

FROM chiseled-base AS runtime
ARG HONUA_STORE_PROFILE
LABEL honua.store.profile=$HONUA_STORE_PROFILE
COPY --from=runtime-assets /runtime-additions/ /


WORKDIR /app
# Application files stay root-owned and read-only to the runtime user; its writable state is
# provisioned under /var/lib/honua and /tmp by stage-runtime.sh.
COPY --from=build /app .
COPY LICENSE THIRD-PARTY-NOTICES.md /app/

USER 1001:1001

# Security and compliance labels
LABEL security.non-root="true" \
      security.capabilities.drop="ALL" \
      security.read-only-root="true" \
      security.user="1001" \
      security.group="1001" \
      description="Honua Geospatial Feature Server" \
      org.opencontainers.image.source="https://github.com/honua-io/honua-server" \
      org.opencontainers.image.description="Chiseled JIT serving image; PostGIS by default, additional stores in the full variant" \
      org.opencontainers.image.licenses="LicenseRef-FCL-1.0-ALv2" \
      honua.runtime.profile="web" \
      honua.runtime.compilation="jit" \
      honua.runtime.distribution="production"

# Immutable deployment identity (#3038). `.dockerignore` excludes `.git/`, so SourceLink
# cannot stamp a commit into the published assemblies from inside the build context; the
# commit SHA is therefore injected here as a runtime environment variable. Placing the ARG
# in the runtime stage keeps a SHA change from invalidating the expensive build layers.
# HONUA_IMAGE_DIGEST is intentionally not set here: an image cannot contain its own digest,
# so deployments inject it (Helm/Terraform/task definition) once the image has been pushed.
ARG HONUA_GIT_SHA=
ARG VERSION=
LABEL org.opencontainers.image.version="${VERSION}"
LABEL org.opencontainers.image.revision="${HONUA_GIT_SHA}"
ENV HONUA_GIT_SHA=${HONUA_GIT_SHA}

ENV HOME=/tmp/honua \
    TMPDIR=/tmp/honua \
    XDG_CACHE_HOME=/tmp/honua/cache \
    TemporaryFiles__StorageDirectory=/tmp/honua/temp \
    FileStorage__LocalStorage__BasePath=/var/lib/honua/storage \
    SceneGeneration__OutputRoot=/var/lib/honua/storage/scenes-generated \
    ASPNETCORE_ENVIRONMENT=Production \
    HONUA_DEFAULT_FONT_PATH=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf \
    ASPNETCORE_HTTP_PORTS= \
    Kestrel__Endpoints__Http__Url=http://+:8080 \
    Kestrel__Endpoints__Http__Protocols=Http1 \
    Kestrel__Endpoints__Grpc__Url=http://+:8081 \
    Kestrel__Endpoints__Grpc__Protocols=Http2 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    DOTNET_EnableDiagnostics=0

# The compiled probe runs without a shell.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD ["/app/honua-healthcheck", "--ready"]

EXPOSE 8080/tcp 8081/tcp

ENTRYPOINT ["dotnet", "Honua.Server.dll"]
