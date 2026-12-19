# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
#
# Web server for the Compose quickstart's static Console (docs/get-started/compose.console.yaml).
# The upstream unprivileged image lags Debian security updates, so this applies them; the nginx
# layout, entrypoint and non-root user are unchanged. .github/workflows/install-images.yml
# rebuilds it weekly.
ARG NGINX_IMAGE=nginxinc/nginx-unprivileged:1.31@sha256:09b0d3eda2aa592d2487f284519419015cab010d7df16cd0fe224b585fc60eb6
FROM ${NGINX_IMAGE}
USER 0:0
RUN set -eux; \
    apt-get update; \
    apt-get -y upgrade; \
    rm -rf /var/lib/apt/lists/*
USER 101:101
