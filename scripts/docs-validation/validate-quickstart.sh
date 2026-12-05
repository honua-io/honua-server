#!/usr/bin/env bash
set -euo pipefail

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
artifacts="${HONUA_DOCS_ARTIFACTS:-${repo_root}/artifacts/docs-validation/quickstart}"
mkdir -p "${artifacts}"

python3 "${repo_root}/scripts/docs-validation/validate_public_install.py" "$@"

receipt="${repo_root}/artifacts/docs-validation/public-install/receipt.json"
if [[ -f "${receipt}" ]]; then
  cp "${receipt}" "${artifacts}/receipt.json"
fi
