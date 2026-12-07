#!/bin/sh
# Exits 0 when any supplied MSBuild/ILC log contains a deterministic compiler,
# Roslyn analyzer, or ILC trim/AOT analysis error that retrying cannot fix.
# Exits 1 for transient failures (network restore errors, ILC OOM kills, empty/missing logs).
set -eu

for log_file in "$@"; do
    if [ -f "$log_file" ] && [ -r "$log_file" ] && [ -s "$log_file" ]; then
        if grep -Eq 'ILC :.*error IL[0-9]{4}:|(^|[^[:alnum:]_])error (IL|CS)[0-9]{4}:' "$log_file"; then
            exit 0
        fi
    fi
done

exit 1
