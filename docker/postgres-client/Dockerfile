# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
#
# PostgreSQL client for the Launch Stack's start-up containers: one hands the scratch volumes to
# the server's user, the other creates the application role on the managed database. It carries
# only the Debian slim base, psql and its libraries: no database server and no privilege-drop helper.
# .github/workflows/install-images.yml rebuilds it weekly so Debian security fixes reach the pin.
ARG DEBIAN_IMAGE=debian:13-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0
FROM ${DEBIAN_IMAGE}
# psql 17 serves the Launch Stack's PostgreSQL 16 engine. It is the client in Debian 13 main, whose
# packages receive security updates across both amd64 and arm64.
RUN set -eux; \
    apt-get update; \
    apt-get -y upgrade; \
    apt-get install -y --no-install-recommends postgresql-client-17; \
    rm -rf /var/lib/apt/lists/*; \
    psql --version
USER 65534:65534
