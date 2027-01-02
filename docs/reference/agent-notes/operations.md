---
type: reference
title: "Published operation agent notes"
description: "Catalog-derived honua.agent-note/v1 operation notes generated from docs/gis/data/capability-matrix.v1.json."
---
# Published operation agent notes

Derived mechanically from `docs/gis/data/capability-matrix.v1.json`. Do not hand-edit;
regenerate with `python3 scripts/ci/fixtures/generate_agent_notes.py --write-published`.

- Schema: `honua.agent-note/v1`
- Source catalog: `docs/gis/data/capability-matrix.v1.json` (`sha256:6d0fc67a90bbb69dacb66fd87e0f0991634546cf57dda3bf97e97e50897d3707`)
- Operation count: 121
- Machine-readable bundle: `docs/reference/agent-notes/operations.v1.json`
- Live per-layer notes: `GET /ogc/features/collections/{collectionId}/agents` and `honua://layers/{layerId}/agents`
- Live per-process notes: `GET /ogc/processes/processes/{processId}/agents` and `honua://operations/{operationId}/agents`

## `admin.control-plane`

- Title: Admin Control Plane
- Metadata path: `/api/v1/capabilities/admin/control-plane/agents`
- MCP resource: `honua://operations/admin/control-plane/agents`
- Declared capabilities: `admin.control-plane`, `protocol:admin-api`
- Caveats: 2 experimental catalog entry/entries; check runtime capability discovery.

## `admin.multi-tenancy`

- Title: Multi-Tenant Operation
- Metadata path: `/api/v1/capabilities/admin/multi-tenancy/agents`
- MCP resource: `honua://operations/admin/multi-tenancy/agents`
- Declared capabilities: `admin.multi-tenancy`
- Caveats: Capability status: internal.

## `ai.agent-operations`

- Title: Agent Operations (Validation Layer)
- Metadata path: `/api/v1/capabilities/ai/agent-operations/agents`
- MCP resource: `honua://operations/ai/agent-operations/agents`
- Declared capabilities: `ai.agent-operations`
- Caveats: No direct external surface declared in capability matrix.

## `ai.approval-workflows`

- Title: Agent Approval Workflows
- Metadata path: `/api/v1/capabilities/ai/approval-workflows/agents`
- MCP resource: `honua://operations/ai/approval-workflows/agents`
- Declared capabilities: `ai.approval-workflows`
- Caveats: No direct external surface declared in capability matrix.

## `ai.mcp-discovery`

- Title: MCP Discovery & Query
- Metadata path: `/api/v1/capabilities/ai/mcp-discovery/agents`
- MCP resource: `honua://operations/ai/mcp-discovery/agents`
- Declared capabilities: `ai.mcp-discovery`

## `ai.spec-apply`

- Title: Spec Apply Execution
- Metadata path: `/api/v1/capabilities/ai/spec-apply/agents`
- MCP resource: `honua://operations/ai/spec-apply/agents`
- Declared capabilities: `ai.spec-apply`

## `ai.spec-artifacts`

- Title: Spec Artifact Retrieval
- Metadata path: `/api/v1/capabilities/ai/spec-artifacts/agents`
- MCP resource: `honua://operations/ai/spec-artifacts/agents`
- Declared capabilities: `ai.spec-artifacts`

## `alerts.dwell`

- Title: Dwell Trigger
- Metadata path: `/api/v1/capabilities/alerts/dwell/agents`
- MCP resource: `honua://operations/alerts/dwell/agents`
- Declared capabilities: `alerts.dwell`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `alerts.enter-exit`

- Title: Enter/Exit Geofence Triggers
- Metadata path: `/api/v1/capabilities/alerts/enter-exit/agents`
- MCP resource: `honua://operations/alerts/enter-exit/agents`
- Declared capabilities: `alerts.enter-exit`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `alerts.evaluation`

- Title: Alert Evaluation Engine
- Metadata path: `/api/v1/capabilities/alerts/evaluation/agents`
- MCP resource: `honua://operations/alerts/evaluation/agents`
- Declared capabilities: `alerts.evaluation`
- Caveats: Capability status: preview.

## `alerts.threshold`

- Title: Threshold Trigger
- Metadata path: `/api/v1/capabilities/alerts/threshold/agents`
- MCP resource: `honua://operations/alerts/threshold/agents`
- Declared capabilities: `alerts.threshold`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `analytics.buffer-aggregate`

- Title: Buffer Aggregate
- Metadata path: `/api/v1/capabilities/analytics/buffer-aggregate/agents`
- MCP resource: `honua://operations/analytics/buffer-aggregate/agents`
- Declared capabilities: `analytics.buffer-aggregate`

## `analytics.clustering`

- Title: Spatial Clustering
- Metadata path: `/api/v1/capabilities/analytics/clustering/agents`
- MCP resource: `honua://operations/analytics/clustering/agents`
- Declared capabilities: `analytics.clustering`

## `analytics.content`

- Title: Analysis Artifact Content
- Metadata path: `/api/v1/capabilities/analytics/content/agents`
- MCP resource: `honua://operations/analytics/content/agents`
- Declared capabilities: `analytics.content`

## `analytics.density`

- Title: Density Binning
- Metadata path: `/api/v1/capabilities/analytics/density/agents`
- MCP resource: `honua://operations/analytics/density/agents`
- Declared capabilities: `analytics.density`

## `analytics.h3`

- Title: H3 Aggregation
- Metadata path: `/api/v1/capabilities/analytics/h3/agents`
- MCP resource: `honua://operations/analytics/h3/agents`
- Declared capabilities: `analytics.h3`

## `analytics.line-of-sight`

- Title: Line of Sight
- Metadata path: `/api/v1/capabilities/analytics/line-of-sight/agents`
- MCP resource: `honua://operations/analytics/line-of-sight/agents`
- Declared capabilities: `analytics.line-of-sight`

## `analytics.reporting`

- Title: Analysis Reporting
- Metadata path: `/api/v1/capabilities/analytics/reporting/agents`
- MCP resource: `honua://operations/analytics/reporting/agents`
- Declared capabilities: `analytics.reporting`

## `analytics.slice`

- Title: Slice / Cross-Section Analysis
- Metadata path: `/api/v1/capabilities/analytics/slice/agents`
- MCP resource: `honua://operations/analytics/slice/agents`
- Declared capabilities: `analytics.slice`

## `analytics.spatial-join`

- Title: Spatial Join
- Metadata path: `/api/v1/capabilities/analytics/spatial-join/agents`
- MCP resource: `honua://operations/analytics/spatial-join/agents`
- Declared capabilities: `analytics.spatial-join`

## `analytics.sun-shadow`

- Title: Sun/Shadow Analysis
- Metadata path: `/api/v1/capabilities/analytics/sun-shadow/agents`
- MCP resource: `honua://operations/analytics/sun-shadow/agents`
- Declared capabilities: `analytics.sun-shadow`

## `analytics.viewshed`

- Title: Viewshed
- Metadata path: `/api/v1/capabilities/analytics/viewshed/agents`
- MCP resource: `honua://operations/analytics/viewshed/agents`
- Declared capabilities: `analytics.viewshed`

## `caching.output-cache`

- Title: Output Caching
- Metadata path: `/api/v1/capabilities/caching/output-cache/agents`
- MCP resource: `honua://operations/caching/output-cache/agents`
- Declared capabilities: `caching.output-cache`
- Caveats: No direct external surface declared in capability matrix.

## `channels.aws-sns`

- Title: AWS SNS Delivery
- Metadata path: `/api/v1/capabilities/channels/aws-sns/agents`
- MCP resource: `honua://operations/channels/aws-sns/agents`
- Declared capabilities: `channels.aws-sns`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `channels.azure-eventgrid`

- Title: Azure Event Grid Delivery
- Metadata path: `/api/v1/capabilities/channels/azure-eventgrid/agents`
- MCP resource: `honua://operations/channels/azure-eventgrid/agents`
- Declared capabilities: `channels.azure-eventgrid`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `channels.digest`

- Title: Digest Delivery
- Metadata path: `/api/v1/capabilities/channels/digest/agents`
- MCP resource: `honua://operations/channels/digest/agents`
- Declared capabilities: `channels.digest`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `channels.email`

- Title: Email Delivery
- Metadata path: `/api/v1/capabilities/channels/email/agents`
- MCP resource: `honua://operations/channels/email/agents`
- Declared capabilities: `channels.email`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `channels.slack`

- Title: Slack Delivery
- Metadata path: `/api/v1/capabilities/channels/slack/agents`
- MCP resource: `honua://operations/channels/slack/agents`
- Declared capabilities: `channels.slack`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `channels.teams`

- Title: Microsoft Teams Delivery
- Metadata path: `/api/v1/capabilities/channels/teams/agents`
- MCP resource: `honua://operations/channels/teams/agents`
- Declared capabilities: `channels.teams`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `channels.webhook`

- Title: Webhook Delivery
- Metadata path: `/api/v1/capabilities/channels/webhook/agents`
- MCP resource: `honua://operations/channels/webhook/agents`
- Declared capabilities: `channels.webhook`
- Caveats: Capability status: preview. No direct external surface declared in capability matrix.

## `collaboration.map-sessions`

- Title: Map Collaboration Sessions
- Metadata path: `/api/v1/capabilities/collaboration/map-sessions/agents`
- MCP resource: `honua://operations/collaboration/map-sessions/agents`
- Declared capabilities: `collaboration.map-sessions`
- Caveats: 3 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `demo.showcase`

- Title: Demo Showcase Surfaces
- Metadata path: `/api/v1/capabilities/demo/showcase/agents`
- MCP resource: `honua://operations/demo/showcase/agents`
- Declared capabilities: `demo.showcase`
- Caveats: 2 experimental catalog entry/entries; check runtime capability discovery.

## `discovery.capability-manifest`

- Title: Capability Manifest
- Metadata path: `/api/v1/capabilities/discovery/capability-manifest/agents`
- MCP resource: `honua://operations/discovery/capability-manifest/agents`
- Declared capabilities: `discovery.capability-manifest`

## `dr.backup-automation`

- Title: Backup Automation
- Metadata path: `/api/v1/capabilities/dr/backup-automation/agents`
- MCP resource: `honua://operations/dr/backup-automation/agents`
- Declared capabilities: `dr.backup-automation`
- Caveats: No direct external surface declared in capability matrix.

## `dr.cache-backup`

- Title: Cache State Backup
- Metadata path: `/api/v1/capabilities/dr/cache-backup/agents`
- MCP resource: `honua://operations/dr/cache-backup/agents`
- Declared capabilities: `dr.cache-backup`
- Caveats: No direct external surface declared in capability matrix.

## `dr.failover`

- Title: Failover Playbooks
- Metadata path: `/api/v1/capabilities/dr/failover/agents`
- MCP resource: `honua://operations/dr/failover/agents`
- Declared capabilities: `dr.failover`
- Caveats: No direct external surface declared in capability matrix.

## `dr.rto-rpo-reporting`

- Title: RTO/RPO Reporting
- Metadata path: `/api/v1/capabilities/dr/rto-rpo-reporting/agents`
- MCP resource: `honua://operations/dr/rto-rpo-reporting/agents`
- Declared capabilities: `dr.rto-rpo-reporting`
- Caveats: No direct external surface declared in capability matrix.

## `editing.branch-versioning`

- Title: Branch Versioning
- Metadata path: `/api/v1/capabilities/editing/branch-versioning/agents`
- MCP resource: `honua://operations/editing/branch-versioning/agents`
- Declared capabilities: `editing.branch-versioning`
- Caveats: 23 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `editing.featureserver-edits`

- Title: FeatureServer Editing
- Metadata path: `/api/v1/capabilities/editing/featureserver-edits/agents`
- MCP resource: `honua://operations/editing/featureserver-edits/agents`
- Declared capabilities: `editing.featureserver-edits`

## `enrichment.datasets`

- Title: Data Enrichment Datasets
- Metadata path: `/api/v1/capabilities/enrichment/datasets/agents`
- MCP resource: `honua://operations/enrichment/datasets/agents`
- Declared capabilities: `enrichment.datasets`

## `fieldops.forms`

- Title: Field Collection Forms
- Metadata path: `/api/v1/capabilities/fieldops/forms/agents`
- MCP resource: `honua://operations/fieldops/forms/agents`
- Declared capabilities: `fieldops.forms`

## `fieldops.offline-sync`

- Title: Offline/Field Sync
- Metadata path: `/api/v1/capabilities/fieldops/offline-sync/agents`
- MCP resource: `honua://operations/fieldops/offline-sync/agents`
- Declared capabilities: `fieldops.offline-sync`
- Caveats: Capability status: preview.

## `format.geoarrow`

- Title: GeoArrow Response Format
- Metadata path: `/api/v1/capabilities/format/geoarrow/agents`
- MCP resource: `honua://operations/format/geoarrow/agents`
- Declared capabilities: `format.geoarrow`
- Caveats: Capability status: live. No direct external surface declared in capability matrix.

## `format.geoparquet`

- Title: GeoParquet Format
- Metadata path: `/api/v1/capabilities/format/geoparquet/agents`
- MCP resource: `honua://operations/format/geoparquet/agents`
- Declared capabilities: `format.geoparquet`
- Caveats: Capability status: live. No direct external surface declared in capability matrix.

## `geocoding.batch`

- Title: Batch Geocoding
- Metadata path: `/api/v1/capabilities/geocoding/batch/agents`
- MCP resource: `honua://operations/geocoding/batch/agents`
- Declared capabilities: `geocoding.batch`

## `geocoding.failover`

- Title: Provider Failover
- Metadata path: `/api/v1/capabilities/geocoding/failover/agents`
- MCP resource: `honua://operations/geocoding/failover/agents`
- Declared capabilities: `geocoding.failover`
- Caveats: No direct external surface declared in capability matrix.

## `geocoding.forward`

- Title: Forward Geocoding
- Metadata path: `/api/v1/capabilities/geocoding/forward/agents`
- MCP resource: `honua://operations/geocoding/forward/agents`
- Declared capabilities: `geocoding.forward`

## `geocoding.reverse`

- Title: Reverse Geocoding
- Metadata path: `/api/v1/capabilities/geocoding/reverse/agents`
- MCP resource: `honua://operations/geocoding/reverse/agents`
- Declared capabilities: `geocoding.reverse`

## `gp.gpu-packs`

- Title: Managed GPU Geoprocessing Packs
- Metadata path: `/api/v1/capabilities/gp/gpu-packs/agents`
- MCP resource: `honua://operations/gp/gpu-packs/agents`
- Declared capabilities: `gp.gpu-packs`
- Caveats: No direct external surface declared in capability matrix.

## `identity.claims-mapping`

- Title: Claims Mapping
- Metadata path: `/api/v1/capabilities/identity/claims-mapping/agents`
- MCP resource: `honua://operations/identity/claims-mapping/agents`
- Declared capabilities: `identity.claims-mapping`
- Caveats: No direct external surface declared in capability matrix.

## `identity.mtls-client-certificate`

- Title: mTLS Client-Certificate Authentication
- Metadata path: `/api/v1/capabilities/identity/mtls-client-certificate/agents`
- MCP resource: `honua://operations/identity/mtls-client-certificate/agents`
- Declared capabilities: `identity.mtls-client-certificate`
- Caveats: 13 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `identity.oidc`

- Title: OIDC Authentication
- Metadata path: `/api/v1/capabilities/identity/oidc/agents`
- MCP resource: `honua://operations/identity/oidc/agents`
- Declared capabilities: `identity.oidc`

## `identity.oidc-multi-provider`

- Title: OIDC Multi-Provider SSO
- Metadata path: `/api/v1/capabilities/identity/oidc-multi-provider/agents`
- MCP resource: `honua://operations/identity/oidc-multi-provider/agents`
- Declared capabilities: `identity.oidc-multi-provider`
- Caveats: No direct external surface declared in capability matrix.

## `identity.portal-sharing`

- Title: Portal Sharing Read Surface
- Metadata path: `/api/v1/capabilities/identity/portal-sharing/agents`
- MCP resource: `honua://operations/identity/portal-sharing/agents`
- Declared capabilities: `identity.portal-sharing`, `protocol:portal`

## `identity.portal-token`

- Title: Portal Token Issuance
- Metadata path: `/api/v1/capabilities/identity/portal-token/agents`
- MCP resource: `honua://operations/identity/portal-token/agents`
- Declared capabilities: `identity.portal-token`, `protocol:portal`

## `identity.saml`

- Title: SAML 2.0 Authentication
- Metadata path: `/api/v1/capabilities/identity/saml/agents`
- MCP resource: `honua://operations/identity/saml/agents`
- Declared capabilities: `identity.saml`

## `identity.scim`

- Title: SCIM 2.0 Provisioning
- Metadata path: `/api/v1/capabilities/identity/scim/agents`
- MCP resource: `honua://operations/identity/scim/agents`
- Declared capabilities: `identity.scim`

## `import.file`

- Title: File Import
- Metadata path: `/api/v1/capabilities/import/file/agents`
- MCP resource: `honua://operations/import/file/agents`
- Declared capabilities: `import.file`

## `import.geoserver`

- Title: GeoServer Import
- Metadata path: `/api/v1/capabilities/import/geoserver/agents`
- MCP resource: `honua://operations/import/geoserver/agents`
- Declared capabilities: `import.geoserver`

## `import.geoservices`

- Title: GeoServices Import
- Metadata path: `/api/v1/capabilities/import/geoservices/agents`
- MCP resource: `honua://operations/import/geoservices/agents`
- Declared capabilities: `import.geoservices`

## `jobs.durable-runtime`

- Title: Durable Job Runtime
- Metadata path: `/api/v1/capabilities/jobs/durable-runtime/agents`
- MCP resource: `honua://operations/jobs/durable-runtime/agents`
- Declared capabilities: `jobs.durable-runtime`
- Caveats: No direct external surface declared in capability matrix.

## `operations.proposals`

- Title: Governed Operation Proposals
- Metadata path: `/api/v1/capabilities/operations/proposals/agents`
- MCP resource: `honua://operations/operations/proposals/agents`
- Declared capabilities: `operations.proposals`
- Caveats: No direct external surface declared in capability matrix.

## `ops.health`

- Title: Health Checks
- Metadata path: `/api/v1/capabilities/ops/health/agents`
- MCP resource: `honua://operations/ops/health/agents`
- Declared capabilities: `ops.health`

## `ops.observability`

- Title: Observability
- Metadata path: `/api/v1/capabilities/ops/observability/agents`
- MCP resource: `honua://operations/ops/observability/agents`
- Declared capabilities: `ops.observability`

## `plugin.sdk`

- Title: Plugin/Extension SDK
- Metadata path: `/api/v1/capabilities/plugin/sdk/agents`
- MCP resource: `honua://operations/plugin/sdk/agents`
- Declared capabilities: `plugin.sdk`
- Caveats: No direct external surface declared in capability matrix.

## `printing.layout-templates`

- Title: Print Layout Templates
- Metadata path: `/api/v1/capabilities/printing/layout-templates/agents`
- MCP resource: `honua://operations/printing/layout-templates/agents`
- Declared capabilities: `printing.layout-templates`
- Caveats: No direct external surface declared in capability matrix.

## `printing.pdf-output`

- Title: PDF Print Output
- Metadata path: `/api/v1/capabilities/printing/pdf-output/agents`
- MCP resource: `honua://operations/printing/pdf-output/agents`
- Declared capabilities: `printing.pdf-output`

## `process.geoprocessing`

- Title: Geoprocessing Task Execution
- Metadata path: `/api/v1/capabilities/process/geoprocessing/agents`
- MCP resource: `honua://operations/process/geoprocessing/agents`
- Declared capabilities: `process.geoprocessing`
- Caveats: Capability status: preview.

## `process.ogc-api-processes`

- Title: OGC API Processes
- Metadata path: `/api/v1/capabilities/process/ogc-api-processes/agents`
- MCP resource: `honua://operations/process/ogc-api-processes/agents`
- Declared capabilities: `process.ogc-api-processes`
- Caveats: Capability status: preview.

## `provider.databricks`

- Title: Databricks SQL Provider
- Metadata path: `/api/v1/capabilities/provider/databricks/agents`
- MCP resource: `honua://operations/provider/databricks/agents`
- Declared capabilities: `provider.databricks`
- Caveats: Capability status: experimental. No direct external surface declared in capability matrix.

## `provider.redshift`

- Title: Amazon Redshift Provider
- Metadata path: `/api/v1/capabilities/provider/redshift/agents`
- MCP resource: `honua://operations/provider/redshift/agents`
- Declared capabilities: `provider.redshift`
- Caveats: Capability status: experimental. No direct external surface declared in capability matrix.

## `provider.snowflake`

- Title: Snowflake Provider
- Metadata path: `/api/v1/capabilities/provider/snowflake/agents`
- MCP resource: `honua://operations/provider/snowflake/agents`
- Declared capabilities: `provider.snowflake`
- Caveats: Capability status: experimental. No direct external surface declared in capability matrix.

## `raster.cloud-cog-serving`

- Title: COG Serving
- Metadata path: `/api/v1/capabilities/raster/cloud-cog-serving/agents`
- MCP resource: `honua://operations/raster/cloud-cog-serving/agents`
- Declared capabilities: `raster.cloud-cog-serving`

## `raster.cloud-storage-config`

- Title: Cloud Storage Configuration
- Metadata path: `/api/v1/capabilities/raster/cloud-storage-config/agents`
- MCP resource: `honua://operations/raster/cloud-storage-config/agents`
- Declared capabilities: `raster.cloud-storage-config`
- Caveats: No direct external surface declared in capability matrix.

## `raster.multidim-coverage`

- Title: Multidimensional Coverage (NetCDF/HDF5/Zarr)
- Metadata path: `/api/v1/capabilities/raster/multidim-coverage/agents`
- MCP resource: `honua://operations/raster/multidim-coverage/agents`
- Declared capabilities: `raster.multidim-coverage`

## `raster.temporal-mosaic`

- Title: Temporal Raster Mosaic
- Metadata path: `/api/v1/capabilities/raster/temporal-mosaic/agents`
- MCP resource: `honua://operations/raster/temporal-mosaic/agents`
- Declared capabilities: `raster.temporal-mosaic`
- Caveats: No direct external surface declared in capability matrix.

## `raster.terrain-rgb`

- Title: Terrain-RGB Tiles
- Metadata path: `/api/v1/capabilities/raster/terrain-rgb/agents`
- MCP resource: `honua://operations/raster/terrain-rgb/agents`
- Declared capabilities: `protocol:terrain-rgb`, `raster.terrain-rgb`

## `routing.solve`

- Title: Network Routing
- Metadata path: `/api/v1/capabilities/routing/solve/agents`
- MCP resource: `honua://operations/routing/solve/agents`
- Declared capabilities: `routing.solve`

## `scene.bim-ingest`

- Title: CityGML/BIM Scene Ingest
- Metadata path: `/api/v1/capabilities/scene/bim-ingest/agents`
- MCP resource: `honua://operations/scene/bim-ingest/agents`
- Declared capabilities: `scene.bim-ingest`
- Caveats: 1 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `scene.catalog`

- Title: Scene Catalog
- Metadata path: `/api/v1/capabilities/scene/catalog/agents`
- MCP resource: `honua://operations/scene/catalog/agents`
- Declared capabilities: `scene.catalog`
- Caveats: Capability status: experimental.

## `scene.pointcloud-ingest`

- Title: Point Cloud Scene Ingest
- Metadata path: `/api/v1/capabilities/scene/pointcloud-ingest/agents`
- MCP resource: `honua://operations/scene/pointcloud-ingest/agents`
- Declared capabilities: `scene.pointcloud-ingest`
- Caveats: 1 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `serve.3d-geovolumes`

- Title: OGC API - 3D GeoVolumes
- Metadata path: `/api/v1/capabilities/serve/3d-geovolumes/agents`
- MCP resource: `honua://operations/serve/3d-geovolumes/agents`
- Declared capabilities: `serve.3d-geovolumes`
- Caveats: 5 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `serve.3d-tiles-scene`

- Title: 3D Tiles Scene Serving
- Metadata path: `/api/v1/capabilities/serve/3d-tiles-scene/agents`
- MCP resource: `honua://operations/serve/3d-tiles-scene/agents`
- Declared capabilities: `serve.3d-tiles-scene`
- Caveats: 17 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `serve.elevation`

- Title: Elevation Query
- Metadata path: `/api/v1/capabilities/serve/elevation/agents`
- MCP resource: `honua://operations/serve/elevation/agents`
- Declared capabilities: `protocol:elevation`, `serve.elevation`

## `serve.geoservices-featureserver`

- Title: FeatureServer Query
- Metadata path: `/api/v1/capabilities/serve/geoservices-featureserver/agents`
- MCP resource: `honua://operations/serve/geoservices-featureserver/agents`
- Declared capabilities: `protocol:featureserver`, `serve.geoservices-featureserver`

## `serve.geoservices-geocodeserver`

- Title: GeocodeServer Discovery
- Metadata path: `/api/v1/capabilities/serve/geoservices-geocodeserver/agents`
- MCP resource: `honua://operations/serve/geoservices-geocodeserver/agents`
- Declared capabilities: `protocol:geocode-server`, `serve.geoservices-geocodeserver`

## `serve.geoservices-geometry-service`

- Title: Geometry Service
- Metadata path: `/api/v1/capabilities/serve/geoservices-geometry-service/agents`
- MCP resource: `honua://operations/serve/geoservices-geometry-service/agents`
- Declared capabilities: `protocol:geometry-service`, `serve.geoservices-geometry-service`

## `serve.geoservices-imageserver`

- Title: ImageServer
- Metadata path: `/api/v1/capabilities/serve/geoservices-imageserver/agents`
- MCP resource: `honua://operations/serve/geoservices-imageserver/agents`
- Declared capabilities: `protocol:image-server`, `serve.geoservices-imageserver`

## `serve.geoservices-mapserver`

- Title: MapServer
- Metadata path: `/api/v1/capabilities/serve/geoservices-mapserver/agents`
- MCP resource: `honua://operations/serve/geoservices-mapserver/agents`
- Declared capabilities: `protocol:mapserver`, `serve.geoservices-mapserver`

## `serve.geoservices-root`

- Title: GeoServices REST Root
- Metadata path: `/api/v1/capabilities/serve/geoservices-root/agents`
- MCP resource: `honua://operations/serve/geoservices-root/agents`
- Declared capabilities: `protocol:geoservices-root`, `serve.geoservices-root`

## `serve.geoservices-vectortileserver`

- Title: VectorTileServer
- Metadata path: `/api/v1/capabilities/serve/geoservices-vectortileserver/agents`
- MCP resource: `honua://operations/serve/geoservices-vectortileserver/agents`
- Declared capabilities: `protocol:vector-tile-server`, `serve.geoservices-vectortileserver`

## `serve.grpc`

- Title: gRPC (geospatial.v1)
- Metadata path: `/api/v1/capabilities/serve/grpc/agents`
- MCP resource: `honua://operations/serve/grpc/agents`
- Declared capabilities: `serve.grpc`
- Caveats: No direct external surface declared in capability matrix.

## `serve.i3s-scene`

- Title: I3S Scene Serving
- Metadata path: `/api/v1/capabilities/serve/i3s-scene/agents`
- MCP resource: `honua://operations/serve/i3s-scene/agents`
- Declared capabilities: `protocol:i3s`, `serve.i3s-scene`
- Caveats: 16 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `serve.odata`

- Title: OData v4
- Metadata path: `/api/v1/capabilities/serve/odata/agents`
- MCP resource: `honua://operations/serve/odata/agents`
- Declared capabilities: `protocol:odata`, `serve.odata`

## `serve.ogc-api-coverages`

- Title: OGC API Coverages
- Metadata path: `/api/v1/capabilities/serve/ogc-api-coverages/agents`
- MCP resource: `honua://operations/serve/ogc-api-coverages/agents`
- Declared capabilities: `serve.ogc-api-coverages`
- Caveats: Capability status: preview.

## `serve.ogc-api-edr`

- Title: OGC API - EDR
- Metadata path: `/api/v1/capabilities/serve/ogc-api-edr/agents`
- MCP resource: `honua://operations/serve/ogc-api-edr/agents`
- Declared capabilities: `serve.ogc-api-edr`
- Caveats: Capability status: preview.

## `serve.ogc-api-features`

- Title: OGC API Features
- Metadata path: `/api/v1/capabilities/serve/ogc-api-features/agents`
- MCP resource: `honua://operations/serve/ogc-api-features/agents`
- Declared capabilities: `cite:OGC API Features 1.0`, `protocol:ogc-features`, `serve.ogc-api-features`

## `serve.ogc-api-maps`

- Title: OGC API Maps
- Metadata path: `/api/v1/capabilities/serve/ogc-api-maps/agents`
- MCP resource: `honua://operations/serve/ogc-api-maps/agents`
- Declared capabilities: `protocol:ogc-maps`, `serve.ogc-api-maps`

## `serve.ogc-api-records`

- Title: OGC API Records
- Metadata path: `/api/v1/capabilities/serve/ogc-api-records/agents`
- MCP resource: `honua://operations/serve/ogc-api-records/agents`
- Declared capabilities: `protocol:ogc-api-records`, `serve.ogc-api-records`

## `serve.ogc-api-tiles`

- Title: OGC API Tiles
- Metadata path: `/api/v1/capabilities/serve/ogc-api-tiles/agents`
- MCP resource: `honua://operations/serve/ogc-api-tiles/agents`
- Declared capabilities: `cite:OGC API Tiles 1.0`, `protocol:ogc-tiles`, `serve.ogc-api-tiles`

## `serve.sensorthings`

- Title: OGC SensorThings API
- Metadata path: `/api/v1/capabilities/serve/sensorthings/agents`
- MCP resource: `honua://operations/serve/sensorthings/agents`
- Declared capabilities: `cite:SensorThings API 1.0`, `serve.sensorthings`

## `serve.stac`

- Title: STAC API
- Metadata path: `/api/v1/capabilities/serve/stac/agents`
- MCP resource: `honua://operations/serve/stac/agents`
- Declared capabilities: `protocol:stac`, `serve.stac`

## `serve.terrain-quantized-mesh`

- Title: Quantized-Mesh Terrain
- Metadata path: `/api/v1/capabilities/serve/terrain-quantized-mesh/agents`
- MCP resource: `honua://operations/serve/terrain-quantized-mesh/agents`
- Declared capabilities: `protocol:quantized-mesh`, `serve.terrain-quantized-mesh`

## `serve.vector-tiles`

- Title: Vector Tiles (MVT/TileJSON/PMTiles)
- Metadata path: `/api/v1/capabilities/serve/vector-tiles/agents`
- MCP resource: `honua://operations/serve/vector-tiles/agents`
- Declared capabilities: `protocol:mvt`, `serve.vector-tiles`

## `serve.wcs`

- Title: WCS 2.0.1
- Metadata path: `/api/v1/capabilities/serve/wcs/agents`
- MCP resource: `honua://operations/serve/wcs/agents`
- Declared capabilities: `cite:WCS 2.0`, `protocol:wcs`, `serve.wcs`

## `serve.wfs`

- Title: WFS 2.0
- Metadata path: `/api/v1/capabilities/serve/wfs/agents`
- MCP resource: `honua://operations/serve/wfs/agents`
- Declared capabilities: `cite:WFS 1.0`, `cite:WFS 1.1`, `cite:WFS 2.0`, `protocol:wfs`, `serve.wfs`

## `serve.wms`

- Title: WMS 1.3
- Metadata path: `/api/v1/capabilities/serve/wms/agents`
- MCP resource: `honua://operations/serve/wms/agents`
- Declared capabilities: `cite:WMS 1.3`, `protocol:wms`, `serve.wms`

## `serve.wmts`

- Title: WMTS 1.0
- Metadata path: `/api/v1/capabilities/serve/wmts/agents`
- MCP resource: `honua://operations/serve/wmts/agents`
- Declared capabilities: `cite:WMTS 1.0`, `protocol:wmts`, `serve.wmts`
- Caveats: Capability status: preview.

## `serve.wps`

- Title: WPS 2.0
- Metadata path: `/api/v1/capabilities/serve/wps/agents`
- MCP resource: `honua://operations/serve/wps/agents`
- Declared capabilities: `cite:WPS 2.0`, `serve.wps`
- Caveats: Capability status: preview.

## `staticmap.high-dpi`

- Title: High-DPI Static Maps
- Metadata path: `/api/v1/capabilities/staticmap/high-dpi/agents`
- MCP resource: `honua://operations/staticmap/high-dpi/agents`
- Declared capabilities: `staticmap.high-dpi`
- Caveats: No direct external surface declared in capability matrix.

## `staticmap.large-dimensions`

- Title: Large Static Maps
- Metadata path: `/api/v1/capabilities/staticmap/large-dimensions/agents`
- MCP resource: `honua://operations/staticmap/large-dimensions/agents`
- Declared capabilities: `staticmap.large-dimensions`
- Caveats: No direct external surface declared in capability matrix.

## `staticmap.rich-overlays`

- Title: Rich Static Map Overlays
- Metadata path: `/api/v1/capabilities/staticmap/rich-overlays/agents`
- MCP resource: `honua://operations/staticmap/rich-overlays/agents`
- Declared capabilities: `staticmap.rich-overlays`
- Caveats: No direct external surface declared in capability matrix.

## `streaming.feature-subscriptions`

- Title: Real-Time Feature Streams
- Metadata path: `/api/v1/capabilities/streaming/feature-subscriptions/agents`
- MCP resource: `honua://operations/streaming/feature-subscriptions/agents`
- Declared capabilities: `streaming.feature-subscriptions`
- Caveats: 7 experimental catalog entry/entries; check runtime capability discovery. Capability status: experimental.

## `styling.auto-suggest`

- Title: Auto-Cartographic Styling
- Metadata path: `/api/v1/capabilities/styling/auto-suggest/agents`
- MCP resource: `honua://operations/styling/auto-suggest/agents`
- Declared capabilities: `styling.auto-suggest`

## `styling.defaults`

- Title: Smart Style Defaults
- Metadata path: `/api/v1/capabilities/styling/defaults/agents`
- MCP resource: `honua://operations/styling/defaults/agents`
- Declared capabilities: `styling.defaults`
- Caveats: No direct external surface declared in capability matrix.

## `styling.ogc-api-styles`

- Title: OGC API Styles
- Metadata path: `/api/v1/capabilities/styling/ogc-api-styles/agents`
- MCP resource: `honua://operations/styling/ogc-api-styles/agents`
- Declared capabilities: `styling.ogc-api-styles`

## `temporal.animation-api`

- Title: Animation API Contract
- Metadata path: `/api/v1/capabilities/temporal/animation-api/agents`
- MCP resource: `honua://operations/temporal/animation-api/agents`
- Declared capabilities: `temporal.animation-api`
- Caveats: No direct external surface declared in capability matrix.

## `temporal.extent-discovery`

- Title: Temporal Extent Discovery
- Metadata path: `/api/v1/capabilities/temporal/extent-discovery/agents`
- MCP resource: `honua://operations/temporal/extent-discovery/agents`
- Declared capabilities: `temporal.extent-discovery`

## `temporal.filtering`

- Title: Temporal Query Filtering
- Metadata path: `/api/v1/capabilities/temporal/filtering/agents`
- MCP resource: `honua://operations/temporal/filtering/agents`
- Declared capabilities: `temporal.filtering`

## `temporal.histogram`

- Title: Temporal Histogram (Date Bins)
- Metadata path: `/api/v1/capabilities/temporal/histogram/agents`
- MCP resource: `honua://operations/temporal/histogram/agents`
- Declared capabilities: `temporal.histogram`

## `temporal.time-series-tiles`

- Title: Time-Series Tile Filtering
- Metadata path: `/api/v1/capabilities/temporal/time-series-tiles/agents`
- MCP resource: `honua://operations/temporal/time-series-tiles/agents`
- Declared capabilities: `temporal.time-series-tiles`
- Caveats: No direct external surface declared in capability matrix.
