# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
#
# Default Compose database image. Grid downloads happen only at build time.
# The default base is Honua's Compose database image (docker/compose-postgres).
# The standalone diagnostic composition (compose.yml) supplies its own PostGIS base.
ARG BASE_IMAGE=ghcr.io/honua-io/honua-server@sha256:10d8f32e441cd6cc2304caafd1d0423d993ddcce5d0198cfd9d23f8ddcbc6822
# Download grids on Honua's maintained Debian 13 database image so callers overriding BASE_IMAGE
# never run apt-get against an older or non-Debian image's package repositories.
FROM ghcr.io/honua-io/honua-server@sha256:10d8f32e441cd6cc2304caafd1d0423d993ddcce5d0198cfd9d23f8ddcbc6822 AS grid-downloads

COPY grids.txt fetch-grids.sh /tmp/proj-grids/
RUN set -eux; \
    apt-get update; \
    apt-get install -y --no-install-recommends curl ca-certificates; \
    rm -rf /var/lib/apt/lists/*; \
    bash /tmp/proj-grids/fetch-grids.sh /tmp/proj-grids/grids.txt /grids

FROM ${BASE_IMAGE}

# The PROJ data directory inside the postgis/postgis image. PROJ searches this
# path (PROJ_DATA / PROJ_LIB) for grid files; dropping the .tif grids here makes
# them discoverable with NETWORK_ENABLED=OFF (no CDN access at runtime).
ARG PROJ_DATA_DIR=/usr/share/proj

COPY --from=grid-downloads /grids/ ${PROJ_DATA_DIR}/

# Keep PROJ offline-deterministic: never reach the CDN at runtime; only the baked
# grids are used. (The base image already defaults to this, set explicitly here.)
ENV PROJ_NETWORK=OFF
