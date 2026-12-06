#!/usr/bin/env bash
# Start a disposable AWS KMS test service and emit a Docker/GitHub-compatible env file.
# Callers remove the named container after the test. With a network, only its members can reach KMS.
set -euo pipefail
if [[ $# -lt 1 || $# -gt 3 || ! $1 =~ ^[a-z0-9][a-z0-9-]*$ ||
      ( $# -eq 3 && ( -z $2 || $3 != --web-identity ) ) ]]; then
  echo "usage: start-test-kms.sh container-name [docker-network [--web-identity]]" >&2
  exit 2
fi
name=$1
network=${2:-}
region=us-east-1
services=kms
if [[ ${3:-} == --web-identity ]]; then
  region=us-west-2
  services=kms,sts
fi
if [[ -n $network ]]; then
  connectivity=(--network "$network")
else
  connectivity=(-p 127.0.0.1::4566)
fi
container=$(docker run -d --name "$name" "${connectivity[@]}" -e SERVICES="$services" \
  -e AWS_DEFAULT_REGION="$region" localstack/localstack:3.6.0)
keep=false
cleanup() {
  if [[ $keep != true ]]; then docker rm -f "$container" >/dev/null || true; fi
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM
for ((attempt=0; attempt<60; attempt++)); do
  if docker exec "$container" awslocal kms list-keys --region "$region" >/dev/null 2>&1; then break; fi
  if ((attempt == 59)); then echo "Disposable KMS did not start" >&2; exit 1; fi
  sleep 1
done
make_key() {
  docker exec "$container" awslocal kms create-key --key-spec SYMMETRIC_DEFAULT \
    --key-usage ENCRYPT_DECRYPT --query KeyMetadata.Arn --output text --region "$region"
}
ring=$(make_key)
connections=$(make_key)
key_arn="^arn:aws:kms:${region}:[0-9]{12}:key/[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}$"
if [[ ! $ring =~ $key_arn || ! $connections =~ $key_arn || $ring == "$connections" ]]; then
  echo "Disposable KMS did not return two distinct key ARNs" >&2
  exit 1
fi
if [[ -n $network ]]; then
  endpoint="$name:4566"
else
  endpoint=$(docker port "$container" 4566/tcp)
fi
if [[ ${3:-} == --web-identity ]]; then
  cat <<ENV
AWS_ROLE_ARN=arn:aws:iam::000000000000:role/honua-refusal
AWS_WEB_IDENTITY_TOKEN_FILE=/tmp/honua-refusal.jwt
AWS_EC2_METADATA_DISABLED=true
AWS_ENDPOINT_URL_STS=http://$endpoint
ENV
else
  cat <<ENV
AWS_REGION=$region
AWS_ACCESS_KEY_ID=test
AWS_SECRET_ACCESS_KEY=test
ENV
fi
cat <<ENV
AWS_ENDPOINT_URL_KMS=http://$endpoint
Operations__SecretChannel__KeyRingProvider=AwsKms
Operations__SecretChannel__AwsKmsKeyArn=$ring
Operations__SecretChannel__AwsKmsConnectionKeyArn=$connections
ENV
if [[ -n ${HONUA_TEST_KMS_ID_FILE:-} ]]; then printf '%s\n' "$container" > "$HONUA_TEST_KMS_ID_FILE"; fi
keep=true
