# syntax=docker/dockerfile:1.7
#
# Honua NVIDIA GeoAI GP Worker (AWS Batch Managed EC2 GPU — RuntimeProfile: gpu-nvidia)
#
# Commercial Honua Server worker image (LicenseRef-FCL-1.0-ALv2) bundling:
#   - Pinned NVIDIA PyTorch CUDA runtime (pass --build-arg NVIDIA_BASE_IMAGE=pytorch/pytorch:2.5.1-cuda12.4-cudnn9-runtime@sha256:<digest>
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
ARG NVIDIA_BASE_IMAGE=pytorch/pytorch:2.5.1-cuda12.4-cudnn9-runtime
ARG NVIDIA_BASE_IMAGE_DIGEST=
FROM ${NVIDIA_BASE_IMAGE}${NVIDIA_BASE_IMAGE_DIGEST} AS runtime

ARG HONUA_SDK_VERSION=0.1.16
ARG GEONEMO_GIT_SHA=d7d7f93cc6d8f9fb28ed6e3d832c229bd32e9d81
ARG CLAY_SOURCE_SHA=f14e698f3c237cabf8d28dec669a362d66625381
ARG HONUA_NVIDIA_PACKS_REPO=https://github.com/honua-io/honua-nvidia-packs.git
ARG HONUA_NVIDIA_PACKS_SHA=e8bc3f53a8718528e562c68f34f820085614d90c
ARG HONUA_FIRE_REPO=https://github.com/honua-io/honua-fire.git
ARG HONUA_FIRE_SHA=ab2b8f6344d4e2cc6dbe1ed8dbd58a7d1fa76dd4
ARG HONUA_FIRE_WEATHER_PACK_SHA=7aae85e9937c0ad4c12278b0b5abd7c4ee1f7398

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
 && apt-get upgrade -y --no-install-recommends \
 && apt-get install -y --no-install-recommends \
      ca-certificates \
      curl \
      git \
 && rm -rf /var/lib/apt/lists/*

# Geospatial stack + GeoNeMo Clay dependencies + Honua SDK (strictly pinned versions)
# hadolint ignore=DL3013
RUN python3 -m pip install --no-cache-dir \
      "timm==1.0.22" \
      "einops==0.8.1" \
      "rasterio==1.4.3" \
      "geopandas==1.0.1" \
      "shapely==2.0.7" \
      "pyproj==3.7.1" \
      "pyarrow==19.0.1" \
      "pystac-client==0.8.6" \
      "requests==2.32.3" \
      "pandas==2.2.3" \
      "honua-sdk==${HONUA_SDK_VERSION}" \
 && git clone --no-checkout https://github.com/Clay-foundation/model.git /opt/clay-source \
 && git -C /opt/clay-source checkout "${CLAY_SOURCE_SHA}" \
 && python3 -m pip install --no-cache-dir --no-deps /opt/clay-source \
 && rm -rf /opt/clay-source/.git \
 && git clone --no-checkout https://github.com/NVIDIA/GeoNeMo.git /opt/geonemo-src \
 && git -C /opt/geonemo-src checkout "${GEONEMO_GIT_SHA}" \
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
RUN git clone --no-checkout "${HONUA_NVIDIA_PACKS_REPO}" /opt/honua-packs \
 && git -C /opt/honua-packs checkout "${HONUA_NVIDIA_PACKS_SHA}" \
 && rm -rf /opt/honua-packs/.git

# Build-time ABI & import smoke check
RUN python3 -c "import torch, timm, einops, rasterio, geopandas, shapely, pyarrow, pandas, honua_sdk, honua_customcode_harness as h; \
    from geonemo.packs.clay.encoder import ClayEncoder; \
    assert hasattr(h, 'run')" \
 && command -v honua-customcode-harness

# Second isolated Python 3.12 environment for the fire-weather pack (does not alter /opt/conda)
COPY docker/worker-nvidia-geoai/fire-requirements.lock /opt/honua/fire-requirements.lock
COPY docker/worker-nvidia-geoai/fire_job.py /opt/honua/fire_job.py
# The harness is installed with --no-deps on purpose: its honua-sdk dependency is only used by the server route.
# hadolint ignore=DL3013
RUN conda create -y --no-default-packages -p /opt/fire-venv python=3.12 pip=26.3.1 \
 && conda clean -afy \
 && /opt/fire-venv/bin/python -m pip install --no-cache-dir --require-hashes --no-deps \
      --only-binary=:all: --no-binary=antlr4-python3-runtime \
      --extra-index-url https://download.pytorch.org/whl/cu130 \
      -r /opt/honua/fire-requirements.lock \
 && git clone --no-checkout "${HONUA_FIRE_REPO}" /tmp/honua-fire-src \
 && git -C /tmp/honua-fire-src checkout "${HONUA_FIRE_SHA}" \
 && /opt/fire-venv/bin/python -m pip install --no-cache-dir --no-deps /tmp/honua-fire-src \
 && rm -rf /tmp/honua-fire-src \
 && git clone --no-checkout "${HONUA_NVIDIA_PACKS_REPO}" /tmp/honua-fire-pack-src \
 && git -C /tmp/honua-fire-pack-src checkout "${HONUA_FIRE_WEATHER_PACK_SHA}" \
 && /opt/fire-venv/bin/python -m pip install --no-cache-dir --no-deps /tmp/honua-fire-pack-src \
 && rm -rf /tmp/honua-fire-pack-src \
 && /opt/fire-venv/bin/python -m pip install --no-cache-dir --no-deps /opt/honua-customcode-harness \
 && printf '{"honua_fire":"%s","honua_nvidia_packs":"%s"}\n' "${HONUA_FIRE_SHA}" "${HONUA_FIRE_WEATHER_PACK_SHA}" > /opt/honua/fire-pack-commits.json \
 && chmod -R a+rX /opt/honua /opt/fire-venv

# Build-time ABI & import smoke check for /opt/fire-venv (no GPU required)
RUN /opt/fire-venv/bin/python -c "import torch, earth2studio, honua_fire, honua_nvidia.fire_weather, honua_customcode_harness.local; \
    assert torch.__version__ == '2.10.0+cu130', torch.__version__; \
    print('fire-venv ok:', torch.__version__, earth2studio.__version__)"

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

# Same image, started by AWS Batch without Honua Server (Batch cannot override ENTRYPOINT): docker build --target fire-direct
FROM runtime AS fire-direct
ENTRYPOINT ["/opt/fire-venv/bin/python", "/opt/honua/fire_job.py"]

# Default target: the worker as Honua Server starts it.
FROM runtime AS worker
