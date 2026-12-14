# Seed runner — applies the canonical client-compat SQL bootstrap and the
# browser-compat YAML seed against postgres after honua completes its migrations. On success it
# writes /tmp/seed-complete and stays up, so client lanes wait on its service_healthy check:
# `docker compose run` starts a lane once a one-shot dependency has started, not finished.

FROM python:3.12-slim@sha256:78387bc3881b8273120a12ebe6c1ab22b018ccc2c9adf565ae1ac9b536e184ea

ENV DEBIAN_FRONTEND=noninteractive

RUN apt-get update \
 && apt-get install -y --no-install-recommends postgresql-client \
 && pip install --no-cache-dir pyyaml \
 && apt-get clean \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /workspace

COPY docker/client-compat/seed/run.sh /usr/local/bin/run-seed
COPY docker/client-compat/seed/geoservices-surfaces.sql /usr/local/share/geoservices-surfaces.sql
# Publishes the PMTiles archive through the running server at the end of the
# seed. Stdlib only - this image has no curl, which is how the first attempt
# failed with 127.
COPY docker/client-compat/seed/publish-pmtiles.py /usr/local/bin/publish-pmtiles.py
# Generates the 3D Tiles / I3S scene from the polygon fixture the same way: a
# scene is a derived artifact only the running server can produce.
COPY docker/client-compat/seed/publish-scene.py /usr/local/bin/publish-scene.py
COPY docker/client-compat/seed/publish-cog.py /usr/local/bin/publish-cog.py
COPY docker/client-compat/seed/publish-attachments.py /usr/local/bin/publish-attachments.py
RUN chmod +x /usr/local/bin/run-seed /usr/local/bin/publish-pmtiles.py /usr/local/bin/publish-scene.py /usr/local/bin/publish-cog.py

# Apply the Compose-only protocol overlay after the frozen fixture is loaded, then mark the seed
# complete. A restarted container clears the marker first, so it is never healthy mid-seed. A failed
# step exits non-zero, which fails every lane that depends on the seed.
ENTRYPOINT ["/bin/bash", "-ec", "rm -f /tmp/seed-complete; /usr/local/bin/run-seed; psql -v ON_ERROR_STOP=1 -f /usr/local/share/geoservices-surfaces.sql; touch /tmp/seed-complete; trap 'exit 0' TERM; sleep infinity & wait"]
