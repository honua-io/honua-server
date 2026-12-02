#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
image="honua-rds-gate:${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"
container="honua-rds-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"
test "$(docker image inspect --format '{{.Os}}/{{.Architecture}}' "$image")" = linux/arm64
umask 077
server_env=$(mktemp)
cleanup() {
    docker rm -f "$container" >/dev/null 2>&1 || true
    docker image rm "$image" >/dev/null 2>&1 || true
    rm -f "$server_env"
}
trap cleanup EXIT
printf '%s\n' "${HONUA_RDS_SERVER_ENV:?Expected the protected server environment}" > "$server_env"
unset HONUA_RDS_SERVER_ENV
HONUA_AWS_SECRETS_VPCE_DNS=$(python3 private_fixture.py)
export HONUA_AWS_SECRETS_VPCE_DNS
HONUA_RDS_EDIT_CANARY=$(python3 -c 'import uuid; print(uuid.uuid4().hex)')
export HONUA_RDS_EDIT_CANARY
docker run -d --name "$container" --network host --env-file "$server_env" \
    -e AWS_REGION -e HONUA_AWS_SECRETS_VPCE_DNS -e SqlServer__EnableTransactionalEditing=true \
    -e Security__RequestSecretReferences__AllowedSecretReferencePrefixes__0="aws:secretsmanager:$HONUA_RDS_APP_SECRET_ARN" \
    -e Kestrel__Endpoints__Http__Url=http://127.0.0.1:18081 \
    -e Kestrel__Endpoints__Grpc__Url=http://127.0.0.1:18082 "$image" >/dev/null
for ((i=0; i<90; ++i)); do
    if curl --silent --fail --output /dev/null http://127.0.0.1:18081/healthz/ready; then break; fi
    sleep 2
done
curl --silent --fail --output /dev/null http://127.0.0.1:18081/healthz/ready
python3 protocol_edits.py
python3 - "$container" <<'PY'
import os, subprocess, sys
from protocol_edits import assert_redacted
log = subprocess.run(["docker", "logs", sys.argv[1]], stdout=subprocess.PIPE,
                     stderr=subprocess.STDOUT, check=True).stdout
assert_redacted(log)
PY
