#!/bin/bash

# OGC WFS 1.0 CITE conformance testing script for Honua Server.

set -euo pipefail

export WFS_SUITE_LABEL="WFS 1.0"
export WFS_SLUG="wfs10"
export WFS_VERSION="1.0.0"
export WFS_SERVER_PORT_DEFAULT="8096"
export WFS_POSTGRES_PORT_DEFAULT="5446"
export WFS_ENV_PREFIX="HONUA_CITE_WFS10"

exec "$(dirname "${BASH_SOURCE[0]}")/lib/run-cite-wfs-legacy.sh" "$@"
