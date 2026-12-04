#!/bin/sh
# Fails the Native AOT publish when a NuGet package not on the allow-list reports trim or AOT warnings.
# ILC summarises each such package as one IL2104 (trim) or IL3053 (AOT) line; the publish keeps those
# non-fatal, so this check is what stops a new unsafe package from reaching the default image unnoticed.
#   check-aot-package-trim-warnings.sh <publish log> <allow-list file>
set -eu

publish_log=$1
allow_list=$2

if [ ! -f "$publish_log" ] || [ ! -r "$publish_log" ] || [ ! -s "$publish_log" ]; then
    echo "Native AOT publish: no publish log at $publish_log to check." >&2
    exit 1
fi

allowed=$(mktemp)
trap 'rm -f "$allowed"' EXIT
sed -e '/^#/d' -e '/^[[:space:]]*$/d' "$allow_list" | sort -u > "$allowed"
reported=$(sed -n "s/.*IL\(2104\|3053\): Assembly '\([^']*\)'.*/\2/p" "$publish_log")
reported=$(printf '%s\n' "$reported" | sed '/^$/d' | sort -u)
unlisted=$(printf '%s\n' "$reported" | sed '/^$/d' | comm -23 - "$allowed")

if [ -n "$unlisted" ]; then
    echo "Native AOT publish: these packages report trim or AOT warnings and are not on $allow_list:" >&2
    printf '  %s\n' $unlisted >&2
    exit 1
fi

echo "Native AOT publish: package trim and AOT warnings limited to the allow-list ($(printf '%s\n' "$reported" | sed '/^$/d' | wc -l | tr -d ' ') reported)."
