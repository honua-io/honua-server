# Leaflet GSR plugin client lane: the tests/js-browser Playwright suite drives the
# Leaflet GSR plugin in the official Playwright image against the compose honua service.

FROM mcr.microsoft.com/playwright:v1.66.0-noble@sha256:34fd38488e4367bb217f88795119f8f07eb2822ee8684d7f24d3430945319bbe

ENV DEBIAN_FRONTEND=noninteractive \
    NODE_OPTIONS="--max-old-space-size=4096" \
    HONUA_BASE_URL="http://honua:5000" \
    CI="1"

RUN apt-get update \
 && apt-get install -y --no-install-recommends curl postgresql-client python3-yaml \
 && apt-get clean \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /workspace

COPY docker/client-compat/leaflet-gsr/run.sh /usr/local/bin/run-leaflet-gsr-lane
RUN chmod +x /usr/local/bin/run-leaflet-gsr-lane

ENTRYPOINT ["/usr/local/bin/run-leaflet-gsr-lane"]
