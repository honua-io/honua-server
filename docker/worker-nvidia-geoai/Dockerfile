# syntax=docker/dockerfile:1.7
#
# Honua NVIDIA GeoAI GP Worker (AWS Batch Managed EC2 GPU — RuntimeProfile: gpu-nvidia)
#
# Commercial Honua Server worker image (LicenseRef-FCL-1.0-ALv2) bundling:
#   - Pinned NVIDIA PyTorch CUDA runtime (pass --build-arg NVIDIA_BASE_IMAGE=pytorch/pytorch:2.14.1-cuda12.6-cudnn9-runtime@sha256:<digest>
#     or NVIDIA_BASE_IMAGE_DIGEST=@sha256:<64-hex> for immutable release builds)
#   - Honua's shared honua_customcode_harness ENTRYPOINT (single-use capability redemption,
#     authenticated broker weights download with SHA-256 verification, env scrub, structured
#     honua.gp.events/v1 journal, BrokerArtifactUploader)
#   - Pinned Apache-2.0 honua-nvidia-packs + NVIDIA/GeoNeMo ClayEncoder (see THIRD-PARTY-NOTICES.md)
#
# Option A security invariants (verified by AwsBatchJobClient.ValidateCredentialFreeGpuDefinition):
#   - Non-root USER 1001:1001, readonlyRootFilesystem=true
#   - Zero JobRoleArn, zero Secrets, zero Volumes/MountPoints/Devices, zero command overrides
#   - AWS_EC2_METADATA_DISABLED=true (+ EC2 Launch Template hop_limit=1 & persistent iptables/ip6tables IMDS DROP)

# Release CI overrides NVIDIA_BASE_IMAGE_DIGEST to an immutable @sha256:<64-hex> digest.
ARG NVIDIA_BASE_IMAGE=pytorch/pytorch:2.14.1-cuda12.6-cudnn9-runtime
ARG NVIDIA_BASE_IMAGE_DIGEST=
FROM ${NVIDIA_BASE_IMAGE}${NVIDIA_BASE_IMAGE_DIGEST} AS runtime

ARG HONUA_SDK_VERSION=0.1.16
ARG GEONEMO_GIT_SHA=d7d7f93cc6d8f9fb28ed6e3d832c229bd32e9d81
ARG CLAY_SOURCE_SHA=f14e698f3c237cabf8d28dec669a362d66625381
ARG HONUA_NVIDIA_PACKS_REPO=https://github.com/honua-io/honua-nvidia-packs.git
ARG HONUA_NVIDIA_PACKS_SHA=e8bc3f53a8718528e562c68f34f820085614d90c

ENV DEBIAN_FRONTEND=noninteractive \
    PIP_NO_CACHE_DIR=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1 \
    PYTHONUNBUFFERED=1 \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONPATH=/opt/geonemo \
    HONUA_BAKED_PACK_ROOT=/opt/honua-packs \
    HONUA_MODELS_DIR=/work/models \
    HONUA_CUSTOMCODE_WORKDIR=/work/out \
    GDAL_NUM_THREADS=ALL_CPUS \
    GDAL_DISABLE_READDIR_ON_OPEN=EMPTY_DIR \
    GDAL_HTTP_MAX_REDIRECTS=0 \
    CPL_VSIL_CURL_ALLOWED_EXTENSIONS=.tif,.tiff,.ovr \
    CURL_CA_BUNDLE=/etc/ssl/certs/ca-certificates.crt \
    AWS_NO_SIGN_REQUEST=YES \
    AWS_EC2_METADATA_DISABLED=true

# hadolint ignore=DL3008
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      ca-certificates \
      curl \
      git \
 && rm -rf /var/lib/apt/lists/*

# Geospatial stack + GeoNeMo Clay dependencies + Honua SDK (strictly pinned versions)
# hadolint ignore=DL3013
RUN python3 -m pip install --no-cache-dir --break-system-packages \
      "Brotli==1.2.1" \
      "certifi==2026.10.18" \
      "dnspython==2.9.2" \
      "einops==0.8.1" \
      "fsspec==2026.6.0" \
      "geopandas==1.1.2" \
      "hatchling==1.33.0" \
      "honua-sdk==${HONUA_SDK_VERSION}" \
      "jaraco.context==6.1.0" \
      "pandas==2.2.3" \
      "pillow==13.0.0" \
      "pyarrow==23.0.1" \
      "pyproj==3.7.1" \
      "pystac-client==0.8.6" \
      "rasterio==1.4.3" \
      "requests==2.33.0" \
      "setuptools==78.1.1" \
      "shapely==2.0.7" \
      "soupsieve==4.0" \
      "timm==1.0.22" \
      "urllib3==2.8.0" \
      "wheel==0.46.2" \
 && git clone --no-checkout https://github.com/Clay-foundation/model.git /opt/clay-source \
 && git -C /opt/clay-source checkout "${CLAY_SOURCE_SHA}" \
 && test "$(git -C /opt/clay-source rev-parse HEAD)" = "${CLAY_SOURCE_SHA}" \
 && python3 -m pip install --no-cache-dir --break-system-packages --no-deps /opt/clay-source \
 && rm -rf /opt/clay-source/.git \
 && git clone --no-checkout https://github.com/NVIDIA/GeoNeMo.git /opt/geonemo-src \
 && git -C /opt/geonemo-src checkout "${GEONEMO_GIT_SHA}" \
 && test "$(git -C /opt/geonemo-src rev-parse HEAD)" = "${GEONEMO_GIT_SHA}" \
 && mkdir -p /opt/geonemo/geonemo/packs \
 && cp -r /opt/geonemo-src/packs/clay /opt/geonemo/geonemo/packs/clay \
 && cp -r /opt/geonemo-src/packs/sentinel /opt/geonemo/geonemo/packs/sentinel \
 && touch /opt/geonemo/geonemo/__init__.py /opt/geonemo/geonemo/packs/__init__.py \
 && rm -rf /opt/geonemo-src

# Install Honua's shared custom-code harness (ENTRYPOINT)
COPY docker/worker-customcode-python/harness /opt/honua-customcode-harness
# hadolint ignore=DL3013
RUN python3 -m pip install --no-cache-dir --break-system-packages \
      --no-deps --no-build-isolation /opt/honua-customcode-harness

# Bake pinned Apache-2.0 honua-nvidia-packs at exact 40-hex commit SHA
RUN git clone --no-checkout "${HONUA_NVIDIA_PACKS_REPO}" /opt/honua-packs \
 && git -C /opt/honua-packs checkout "${HONUA_NVIDIA_PACKS_SHA}" \
 && test "$(git -C /opt/honua-packs rev-parse HEAD)" = "${HONUA_NVIDIA_PACKS_SHA}" \
 && rm -rf /opt/honua-packs/.git

# Build-time ABI & import smoke check
RUN python3 -c "import torch, timm, einops, rasterio, geopandas, shapely, pyarrow, pandas, honua_sdk, honua_customcode_harness as h; \
    from geonemo.packs.clay.encoder import ClayEncoder; \
    assert hasattr(h, 'run')" \
 && command -v honua-customcode-harness

RUN groupadd --gid 1001 --system honua \
 && useradd --uid 1001 --gid 1001 --system --no-create-home --shell /usr/sbin/nologin honua \
 && mkdir -p /work/src /work/out /work/models /opt/honua-models \
 && chown -R 1001:1001 /work

WORKDIR /work

LABEL org.opencontainers.image.title="honua-worker-nvidia-geoai" \
      org.opencontainers.image.description="Honua Managed GPU worker running NVIDIA GeoNeMo packs under honua-customcode-harness." \
      org.opencontainers.image.licenses="LicenseRef-FCL-1.0-ALv2" \
      honua.runtime.profile="gpu-nvidia" \
      security.non-root="true" \
      security.user="1001"

COPY LICENSE THIRD-PARTY-NOTICES.md /usr/share/doc/honua/
USER 1001:1001

ENTRYPOINT ["honua-customcode-harness"]
