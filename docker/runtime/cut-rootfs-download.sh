#!/bin/sh
set -eu
url=$1
output=$2
max_attempts=5
for attempt in 1 2 3 4 5; do
    http_code=000
    status=0
    if http_code=$(curl --silent --show-error --location --connect-timeout 15 --max-time 120 \
        --output "$output" --write-out '%{http_code}' "$url"); then
        case "$http_code" in
            2??) exit 0 ;;
            5??|408|429) ;;
            *) echo "Download failed with HTTP $http_code: $url" >&2; exit 22 ;;
        esac
    else
        status=$?
    fi
    rm -f "$output"
    echo "Download failed (attempt $attempt/$max_attempts, exit $status, HTTP $http_code): $url" >&2
    if [ "$attempt" -lt "$max_attempts" ]; then
        sleep "$((attempt * 2))"
    fi
done
if [ "$status" -ne 0 ]; then
    exit "$status"
fi
exit 22
