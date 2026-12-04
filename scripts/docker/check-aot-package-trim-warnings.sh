#!/bin/sh
# Fails the Native AOT publish when a NuGet package not on the allow-list reports trim warnings.
# ILC summarises each such package as one IL2104 line; the publish keeps those non-fatal, so this
# check is what stops a new trim-unsafe package from reaching the default image unnoticed.
#   check-aot-package-trim-warnings.sh <publish log> <allow-list file>
set -eu

publish_log=$1
allow_list=$2

reported=$(sed -n "s/.*IL2104: Assembly '\([^']*\)'.*/\1/p" "$publish_log" | sort -u)
allowed=$(grep -v -e '^#' -e '^[[:space:]]*$' "$allow_list" | sort -u)
unlisted=$(printf '%s\n' "$reported" | grep -v -x -F -e "$allowed" | grep -v '^$' || true)

if [ -n "$unlisted" ]; then
    echo "Native AOT publish: these packages report trim warnings and are not on $allow_list:" >&2
    printf '  %s\n' $unlisted >&2
    exit 1
fi

echo "Native AOT publish: package trim warnings limited to the allow-list ($(printf '%s\n' "$reported" | grep -c . || true) reported)."
