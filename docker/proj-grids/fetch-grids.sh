#!/usr/bin/env bash
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
#
# Fetch the PROJ grid files listed in grids.txt from the PROJ CDN into the PROJ
# data directory (issue #1501). Used at image-build time by Dockerfile, and also
# runnable against a live PROJ data path for local provisioning.
#
# Usage:
#   fetch-grids.sh <manifest> <proj-data-dir>
#
# The manifest is grids.txt (`<filename> <sha256>` per line; '#' comments and
# blank lines ignored). Each grid is downloaded over HTTPS from
# ${PROJ_CDN_BASE:-https://cdn.proj.org} and verified against its pinned SHA-256
# digest before being moved into place. The download fails loudly (non-zero
# exit) if any manifest entry is invalid, missing, empty, or fails verification,
# so a broken image is never produced.

set -euo pipefail

MANIFEST="${1:?usage: fetch-grids.sh <manifest> <proj-data-dir>}"
PROJ_DATA_DIR="${2:?usage: fetch-grids.sh <manifest> <proj-data-dir>}"
CDN_BASE="${PROJ_CDN_BASE:-https://cdn.proj.org}"
CDN_BASE="${CDN_BASE%/}"

if [[ ! "$CDN_BASE" =~ ^https://[^[:space:]]+$ ]]; then
    echo "ERROR: PROJ_CDN_BASE must use https:// (got '${CDN_BASE}')" >&2
    exit 1
fi

sha256_file() {
    local file="$1"
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$file" | awk '{print $1}'
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$file" | awk '{print $1}'
    else
        echo "ERROR: sha256sum or shasum is required to verify PROJ grids" >&2
        return 1
    fi
}

mkdir -p "$PROJ_DATA_DIR"

tmp_file=""
cleanup() {
    if [ -n "$tmp_file" ] && [ -e "$tmp_file" ]; then
        rm -f "$tmp_file"
    fi
}
trap cleanup EXIT

count=0
while IFS= read -r raw_line || [ -n "$raw_line" ]; do
    # Strip comments and surrounding whitespace.
    line="${raw_line%%#*}"
    line="$(printf '%s' "$line" | sed -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//')"
    [ -z "$line" ] && continue

    read -r name expected_sha256 extra <<< "$line"
    if [ -z "${name:-}" ] || [ -z "${expected_sha256:-}" ] || [ -n "${extra:-}" ]; then
        echo "ERROR: invalid manifest entry (expected '<filename> <sha256>'): '${line}'" >&2
        exit 1
    fi
    if [[ ! "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]] || [[ "$name" == *..* ]]; then
        echo "ERROR: invalid grid filename '${name}'" >&2
        exit 1
    fi
    if [[ ! "$expected_sha256" =~ ^[a-f0-9]{64}$ ]]; then
        echo "ERROR: invalid sha256 digest for '${name}': '${expected_sha256}'" >&2
        exit 1
    fi

    url="${CDN_BASE}/${name}"
    dest="${PROJ_DATA_DIR}/${name}"
    tmp_file="$(mktemp "${PROJ_DATA_DIR}/.proj-grid.XXXXXX")"
    echo "Fetching ${url}"
    if ! curl --fail --proto '=https' --proto-redir '=https' -sSL -o "$tmp_file" "$url"; then
        echo "ERROR: failed to download grid '${name}' from ${url}" >&2
        exit 1
    fi
    if [ ! -s "$tmp_file" ]; then
        echo "ERROR: downloaded grid '${name}' is empty" >&2
        exit 1
    fi
    actual_sha256="$(sha256_file "$tmp_file")"
    if [ "$actual_sha256" != "$expected_sha256" ]; then
        echo "ERROR: sha256 mismatch for '${name}' (expected ${expected_sha256}, got ${actual_sha256})" >&2
        exit 1
    fi
    chmod 0644 "$tmp_file"
    mv -f "$tmp_file" "$dest"
    tmp_file=""
    count=$((count + 1))
done < "$MANIFEST"

if [ "$count" -eq 0 ]; then
    echo "ERROR: manifest '${MANIFEST}' contained no grid entries" >&2
    exit 1
fi

echo "Provisioned ${count} PROJ grid file(s) into ${PROJ_DATA_DIR}"
