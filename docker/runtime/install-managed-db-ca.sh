#!/bin/sh
set -eu

mode=${1:-}
target=${2:-}
bundle_url="https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem"
bundle_sha256="90a6f1a7978a1b1b096dca6c57511ca48d3b8cf052f8e704baf358f34ea2f21b"

case "$mode" in
    --append|--write)
        if [ -z "$target" ]; then
            echo "Usage: $0 (--append <ca-bundle-path> | --write <anchor-file-path>)" >&2
            exit 1
        fi
        ;;
    *)
        echo "Usage: $0 (--append <ca-bundle-path> | --write <anchor-file-path>)" >&2
        exit 1
        ;;
esac

tmp_bundle=$(mktemp /tmp/managed-db-ca.XXXXXX.pem)
checksum_file=$(mktemp /tmp/managed-db-ca.XXXXXX.sha256)
trap 'rm -f "$tmp_bundle" "$checksum_file"' EXIT

curl -fsSL "$bundle_url" -o "$tmp_bundle"
printf '%s  %s\n' "$bundle_sha256" "$tmp_bundle" > "$checksum_file"
sha256sum -c "$checksum_file"

if [ "$mode" = "--append" ]; then
    test -f "$target"
    cat "$tmp_bundle" >> "$target"
else
    install -m 0644 "$tmp_bundle" "$target"
fi
