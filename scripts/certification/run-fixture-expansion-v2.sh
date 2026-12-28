#!/usr/bin/env bash
# Wrapper for executing the FIX2-* fixture expansion harness or its offline self-tests.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
cd "${REPO_ROOT}"

if [[ "${1:-}" == "--self-test" ]]; then
  python3 scripts/certification/verify-fixture-expansion-v2.py
  python3 -m unittest scripts/certification/test_verify_fixture_expansion_v2.py -v
  python3 -m unittest scripts/certification/test_run_fixture_expansion_v2.py -v
  exit 0
fi

exec python3 scripts/certification/run-fixture-expansion-v2.py "$@"
