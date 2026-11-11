#!/usr/bin/env bash
# Runs every tests/dotnet/*.UnitTests project (Release, prebuilt) and prints one summary line each.
set -uo pipefail
label=$1; out=artifacts/$label-tests; mkdir -p "$out"
for proj in tests/dotnet/*.UnitTests/*.csproj; do
  name=$(basename "$proj" .csproj); start=$(date +%s)
  timeout 1500 dotnet test "$proj" -c Release --no-build --no-restore \
    --logger "trx;LogFileName=$name.trx" --results-directory "$out" > "$out/$name.log" 2>&1
  rc=$?
  summary=$(grep -E '^(Passed!|Failed!)|Total tests|error' "$out/$name.log" | tail -1 | tr -s ' ')
  echo "$name rc=$rc secs=$(( $(date +%s)-start )) $summary"
done
