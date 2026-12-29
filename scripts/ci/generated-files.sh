#!/usr/bin/env bash
# Sourced allowlist of repository-state projections; never include authored inputs.
GENERATED_FILES=(
  docs/gis/data/feature-catalog.json
  docs/gis/data/admin-openapi-operation-ids.json
  docs/gis/data/admin-mcp-projection-manifest.json
  docs/gis/data/mcp-tool-roster.v1.json
  docs/gis/data/geoservices-rest-parity.json
  docs/gis/data/compatibility-matrix.v1.json
  docs/reference/compatibility/client-matrix.md
  docs/gis/data/capability-matrix.v1.json
  docs/reference/agent-notes/operations.v1.json
  docs/reference/agent-notes/operations.md
  docs/okf/capabilities
)
