# OpenLayers client interop lane. Uses the official Playwright image so the
# headless Chromium matches what tests/js-browser/ expects.

FROM mcr.microsoft.com/playwright:v1.66.0-noble@sha256:34fd38488e4367bb217f88795119f8f07eb2822ee8684d7f24d3430945319bbe

ENV DEBIAN_FRONTEND=noninteractive \
    NODE_OPTIONS="--max-old-space-size=4096" \
    HONUA_BASE_URL="http://honua:5000" \
    CI="1"

RUN apt-get update \
 && apt-get install -y --no-install-recommends curl jq python3 \
 && apt-get clean \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /workspace

COPY docker/client-compat/openlayers/run.sh /usr/local/bin/run-openlayers-lane
RUN chmod +x /usr/local/bin/run-openlayers-lane

ENTRYPOINT ["/usr/local/bin/run-openlayers-lane"]
