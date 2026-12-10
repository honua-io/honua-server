# RustGIS independent desktop client lane: the RustGIS engine, headless, through its
# Python package. Compose (docker/client-compat/compose.yml, `rustgis` service) mounts
# ../../tests:/workspace/tests:ro and ../../artifacts/client-interop/rustgis:/output and
# sets HONUA_BASE_URL to the compose `honua` service.

FROM python:3.12-slim-bookworm@sha256:782412e85d0f0984994c290652577d4018aff08145c85b262bb63dc0c7522254

ENV PYTHONUNBUFFERED=1 \
    PYTHONDONTWRITEBYTECODE=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1 \
    PIP_NO_CACHE_DIR=1

RUN apt-get update \
 && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
 && apt-get clean \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /workspace

COPY docker/client-compat/rustgis/requirements.txt /tmp/requirements.txt
RUN pip install --no-cache-dir -r /tmp/requirements.txt

COPY docker/client-compat/rustgis/run.sh /usr/local/bin/run-rustgis-lane
RUN chmod +x /usr/local/bin/run-rustgis-lane

ENTRYPOINT ["/usr/local/bin/run-rustgis-lane"]
