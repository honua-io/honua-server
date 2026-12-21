#!/usr/bin/env bash
# Puts the TeamEngine console archive at the given path inside a CITE runner container.
#
# Every suite needs the same archive. Maven Central answers HTTP 429 to a host that fetches it once
# per suite, so the first download is kept in the cache directory the suites share and later
# runners copy it from there.
set -euo pipefail

version=${1:?usage: fetch-teamengine-console.sh <version> <destination.zip>}
destination=${2:?usage: fetch-teamengine-console.sh <version> <destination.zip>}
case "${version}" in
    6.0.0-RC2) sha256=83271c743891a4609c20395e44456becad74bc893645e05070ec85420820ba2a ;;
    *)
        echo "No pinned checksum for TeamEngine console ${version}; add one to $(basename "$0")." >&2
        exit 2
        ;;
esac
url="https://repo1.maven.org/maven2/org/opengis/cite/teamengine/teamengine-console/${version}/teamengine-console-${version}-bin.zip"
cache_dir=${TEAMENGINE_CONSOLE_CACHE:-/teamengine-console-cache}
cached="${cache_dir}/teamengine-console-${version}-bin.zip"

matches_pin() {
    printf '%s  %s\n' "${sha256}" "$1" | sha256sum -c - >/dev/null 2>&1
}

if [ -f "${cached}" ] && matches_pin "${cached}"; then
    cp "${cached}" "${destination}"
    echo "TeamEngine console ${version} copied from the shared cache."
    exit 0
fi

curl -sS --fail --retry 12 --retry-delay 5 --retry-max-time 300 --retry-all-errors -L \
    -o "${destination}" "${url}"
if ! matches_pin "${destination}"; then
    echo "TeamEngine console ${version} from ${url} does not match sha256 ${sha256}." >&2
    exit 1
fi

if [ -d "${cache_dir}" ] && [ -w "${cache_dir}" ]; then
    staged="${cached}.$$"
    if cp "${destination}" "${staged}" && mv -f "${staged}" "${cached}"; then
        echo "TeamEngine console ${version} downloaded and cached."
    else
        rm -f "${staged}"
    fi
fi
