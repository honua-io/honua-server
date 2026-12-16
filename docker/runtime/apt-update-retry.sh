#!/bin/sh
# Retry transient Ubuntu archive mirror-sync failures (e.g. Packages.gz size
# mismatches while security.ubuntu.com updates InRelease) with clean apt lists.
set -eu
lists_dir=${HONUA_APT_LISTS_DIR-/var/lib/apt/lists}
case "$lists_dir" in
    ""|/)
        echo "refusing unsafe apt lists directory: '$lists_dir'" >&2
        exit 2
        ;;
esac
status=1
for attempt in 1 2 3; do
    if apt-get update -o Acquire::Retries=3 "$@"; then
        exit 0
    else
        status=$?
    fi
    echo "apt-get update failed (attempt $attempt/3, exit $status)" >&2
    if [ -d "$lists_dir" ]; then
        find "$lists_dir" -mindepth 1 -delete
    fi
    if [ "$attempt" -lt 3 ]; then
        sleep "$((attempt * 5))"
    fi
done
exit "$status"
