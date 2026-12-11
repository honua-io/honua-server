# syntax=docker/dockerfile:1.7
#
# Honua NVIDIA GeoAI GP Worker (AWS Batch Managed EC2 GPU — RuntimeProfile: gpu-nvidia)
#
# Commercial Honua Server worker image (LicenseRef-FCL-1.0-ALv2) bundling:
#   - Pinned NVIDIA PyTorch CUDA runtime (@sha256 digest required for release builds)
#   - Honua's shared honua_customcode_harness ENTRYPOINT (single-use capability redemption,
#     authenticated broker weights download with SHA-256 verification, env scrub, structured
#     honua.gp.events/v1 journal, BrokerArtifactUploader)
#   - Pinned Apache-2.0 honua-nvidia-packs + NVIDIA/GeoNeMo ClayEncoder (see THIRD-PARTY-NOTICES.md)
#
# Option A security invariants (verified by AwsBatchJobClient.ValidateCredentialFreeGpuDefinition):
#   - Non-root USER 1001:1001
#   - Zero JobRoleArn, zero Secrets, zero Volumes/MountPoints/Devices
#   - AWS_EC2_METADATA_DISABLED=true (+ EC2 Launch Template hop_limit=1 & DOCKER-USER IMDS DROP)

ARG NVIDIA_BASE_IMAGE=pytorch/pytorch:2.5.1-cuda12.4-cudnn9-runtime
FROM ${NVIDIA_BASE_IMAGE} AS runtime

ARG HONUA_SDK_VERSION=0.1.16
ARG GEONEMO_GIT_REF=main
ARG CLAY_SOURCE_SHA=f14e698f3c237cabf8d28dec669a362d66625381
ARG HONUA_NVIDIA_PACKS_REPO=https://github.com/honua-io/honua-nvidia-packs.git
ARG HONUA_NVIDIA_PACKS_SHA=e2f4fc575711fd6ed2c84bc2ab7e2926d6395286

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

# Geospatial stack + GeoNeMo Clay dependencies + Honua SDK
# hadolint ignore=DL3013
RUN python3 -m pip install --no-cache-dir \
      "timm==1.0.22" \
      "einops==0.8.1" \
      "rasterio>=1.4" \
      "geopandas>=1.0" \
      "shapely>=2.0" \
      "pyproj>=3.6" \
      "pyarrow>=16.0" \
      "pystac-client>=0.8" \
      "requests>=2.32" \
      "honua-sdk==${HONUA_SDK_VERSION}" \
 && git clone https://github.com/Clay-foundation/model.git /opt/clay-source \
 && git -C /opt/clay-source checkout "${CLAY_SOURCE_SHA}" \
 && python3 -m pip install --no-cache-dir --no-deps /opt/clay-source \
 && rm -rf /opt/clay-source/.git \
 && git clone --depth 1 --branch "${GEONEMO_GIT_REF}" https://github.com/NVIDIA/GeoNeMo.git /opt/geonemo-src \
 && mkdir -p /opt/geonemo/geonemo/packs \
 && cp -r /opt/geonemo-src/packs/clay /opt/geonemo/geonemo/packs/clay \
 && cp -r /opt/geonemo-src/packs/sentinel /opt/geonemo/geonemo/packs/sentinel \
 && touch /opt/geonemo/geonemo/__init__.py /opt/geonemo/geonemo/packs/__init__.py \
 && rm -rf /opt/geonemo-src

# Install Honua's shared custom-code harness (ENTRYPOINT)
COPY docker/worker-customcode-python/harness /opt/honua-customcode-harness
# hadolint ignore=DL3013
RUN python3 -m pip install --no-cache-dir /opt/honua-customcode-harness

# Bake pinned Apache-2.0 honua-nvidia-packs at exact 40-hex commit SHA
RUN git clone "${HONUA_NVIDIA_PACKS_REPO}" /opt/honua-packs \
 && git -C /opt/honua-packs checkout "${HONUA_NVIDIA_PACKS_SHA}" \
 && rm -rf /opt/honua-packs/.git

# Build-time ABI & import smoke check
RUN python3 -c "import torch, timm, einops, rasterio, geopandas, shapely, pyarrow, honua_sdk, honua_customcode_harness as h; \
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
