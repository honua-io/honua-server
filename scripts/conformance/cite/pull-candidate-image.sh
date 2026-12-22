#!/usr/bin/env bash
# Tag the immutable candidate image as honua-server:latest after proving its digest and source commit.
# Requires SERVER_IMAGE, SOURCE_SHA, GH_TOKEN and GITHUB_ACTOR.
set -euo pipefail
[[ "$SERVER_IMAGE" =~ ^ghcr\.io/honua-io/honua-server@sha256:[0-9a-f]{64}$ ]] || {
  echo '::error::server_image must be the canonical lowercase immutable GHCR digest reference'; exit 1;
}
[[ "$SOURCE_SHA" =~ ^[0-9a-f]{40}$ ]] || {
  echo '::error::source_sha must be a full lowercase commit'; exit 1;
}
echo "$GH_TOKEN" | docker login ghcr.io -u "$GITHUB_ACTOR" --password-stdin >/dev/null
docker pull "$SERVER_IMAGE"
docker tag "$SERVER_IMAGE" honua-server:latest
revision="$(docker image inspect honua-server:latest --format '{{ index .Config.Labels "org.opencontainers.image.revision" }}')"
[[ "$revision" == "$SOURCE_SHA" ]] || {
  echo '::error::candidate image revision label does not match source_sha'; exit 1;
}
docker image inspect honua-server:latest --format '{{json .RepoDigests}}' |
   jq -e --arg digest "${SERVER_IMAGE##*@}" 'any(.[]; endswith("@" + $digest))' >/dev/null || {
     echo '::error::pulled image inspection does not contain the requested digest'; exit 1;
   }
