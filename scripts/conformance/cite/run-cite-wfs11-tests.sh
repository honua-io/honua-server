#!/bin/bash

# OGC WFS 1.1 CITE conformance testing script for Honua Server.

set -euo pipefail

export WFS_SUITE_LABEL="WFS 1.1"
export WFS_SLUG="wfs11"
export WFS_VERSION="1.1.0"
export WFS_SERVER_PORT_DEFAULT="8097"
export WFS_POSTGRES_PORT_DEFAULT="5447"
export WFS_ENV_PREFIX="HONUA_CITE_WFS11"

exec "$(dirname "${BASH_SOURCE[0]}")/lib/run-cite-wfs-legacy.sh" "$@"
