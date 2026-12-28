---
type: index
title: "Guides"
description: "Task-oriented guides, grouped by what you want to do."
---
# Guides

Task-oriented guides, grouped by what you want to do. New to Honua? Start with the [quickstart](../get-started/quickstart.md).

Examples use `http://localhost:8080`, the repository Compose default. A quickstart install publishes on `18080`; substitute your own base URL throughout.

## Publish data

| I want to… | Guide |
|---|---|
| Import GeoJSON, Shapefile, GeoPackage, FileGDB, and other files | [Import files](publish/import-files.md) |
| Keep an import's source CRS or explicitly reproject it | [Choose the import coordinate system](publish/choose-import-coordinate-system.md) |
| Group services into folders and move them safely | [Organize services in folders](publish/organize-services-in-folders.md) |
| Import a private `s3://` object with the host identity | [Import from object storage](publish/import-from-object-storage.md) |
| Pull layers from a live GeoServices REST service | [Import from GeoServices REST services](publish/import-from-geoservices-rest.md) |
| Serve tables already in my PostGIS / SQL Server / Oracle database | [Serve existing databases](publish/serve-existing-databases.md) |
| Publish a table as a layer on every protocol | [Publish layers](publish/publish-layers.md) |
| Publish GeoTIFF and other rasters | [Publish rasters](publish/publish-rasters.md) |
| Serve vector tiles, tile caches, and PMTiles | [Publish tiles](publish/publish-tiles.md) |
| Export a parcels layer as cloud-native PMTiles and GeoParquet files | [Share parcels as files](publish/export-as-files.md) |
| Serve terrain and elevation tiles | [Publish terrain and elevation](publish/publish-terrain-and-elevation.md) |
| Serve 3D Tiles scenes | [Publish 3D scenes](publish/publish-3d-scenes.md) |
| See all 3D Tiles, terrain, elevation, and I3S surfaces together | [3D in Honua](3d-in-honua.md) |

## Find published data

| I want to… | Guide |
|---|---|
| See how a published layer, scene, or process becomes findable | [How published data becomes findable](catalog/catalog-and-discovery.md) |

## Style maps

| I want to… | Guide |
|---|---|
| Style layers with renderers and MapLibre styles | [Style maps](style/style-maps.md) |
| Reuse my GeoServer SLD styles | [Import SLD styles](style/import-sld-styles.md) |

## Query and analyze

| I want to… | Guide |
|---|---|
| Query features with filters across protocols | [Query features](query-analyze/query-features.md) |
| Export data to GeoJSON, GeoParquet, and other formats | [Export data](query-analyze/export-data.md) |
| Run server-side geoprocessing jobs | [Run geoprocessing](query-analyze/run-geoprocessing.md) |
| Run geoprocessing locally and prototype your own GP process | [Local GP dev quickstart](query-analyze/gp-local-dev-quickstart.md) |
| Query temporal data and time series | [Work with time](query-analyze/work-with-time.md) |
| Automate recurring data workflows | [Automate workflows](query-analyze/automate-workflows.md) |

## Connect clients

| I want to… | Guide |
|---|---|
| Connect a standards-capable field client | [Third-party field clients](connect/field-clients.md) |
| Connect QGIS | [QGIS](connect/qgis.md) |
| Analyze layers in Excel or Power BI | [Excel and Power BI](connect/excel-power-bi.md) |
| Build MapLibre web maps | [MapLibre web maps](connect/maplibre-web-maps.md) |
| Let AI agents use the server via MCP | [AI agents (MCP)](connect/ai-agents-mcp.md) |
| Set operating rules for a coding agent on an install | [Work with AI coding agents](connect/working-with-ai-agents.md) |
| Load task-specific install and operating workflows | [Honua operating skills](connect/operating-skills.md) |

## Edit data

| I want to… | Guide |
|---|---|
| Create, update, and delete features | [Edit features](edit/edit-features.md) |
| Manage attachments and related records | [Attachments and related records](edit/attachments-and-related-records.md) |
| Receive Preview change events and trigger external actions | [React to changes](edit/react-to-changes.md) |

## Secure

| I want to… | Guide |
|---|---|
| Set up the admin key, OIDC, and tokens | [Authentication](secure/authentication.md) |
| Control who can read or write each layer | [Access control](secure/access-control.md) |
| Review and approve an agent's proposed change as a person | [Approve agent changes](secure/approve-agent-changes.md) |
| Enable TLS and mutual TLS | [TLS and mTLS](secure/tls-and-mtls.md) |
| Harden a deployment before go-live | [Production checklist](secure/production-checklist.md) |
| Track SOC 2 / FedRAMP readiness | [Compliance](secure/compliance.md) |

## Deploy and operate

| I want to… | Guide |
|---|---|
| Run locally with Docker Compose | [Docker Compose](deploy/docker-compose.md) |
| Select PostGIS-only or additional database stores | [Choose the serving image](deploy/choose-serving-image.md) |
| Validate pilot prerequisites and first-hour failure modes | [Pilot onboarding runbook](deploy/pilot-onboarding-runbook.md) |
| Run without containers for development | [Local development](deploy/local-development.md) |
| Deploy on Kubernetes | [Kubernetes](deploy/kubernetes.md) |
| Deploy on AWS or Azure | [Cloud deployments](deploy/cloud-deployments.md) |
| Configure the server with environment variables | [Configuration](deploy/configuration.md) |
| Understand the operate loop, two seats, autonomy ladder, and rollback taxonomy | [Operating Honua](operate/README.md) |
| Monitor health, metrics, and alerts | [Monitoring](deploy/monitoring.md) |
| Back up and restore | [Backup and restore](deploy/backup-and-restore.md) |
| Scale and tune performance | [Scaling and performance](deploy/scaling-and-performance.md) |
| Upgrade or roll back a release | [Upgrade and rollback](deploy/upgrade-and-rollback.md) |
| Tune outbound HTTP resilience | [HTTP client resilience](deploy/scaling-and-performance.md#outbound-http-resilience) |
| Fix a broken deployment | [Troubleshooting](deploy/troubleshooting.md) |

## Migrate services

| I want to… | Guide |
|---|---|
| Migrate a GeoServices REST service | [From GeoServices REST](migrate/from-geoservices-rest.md) |
| Migrate from GeoServer | [From GeoServer](migrate/from-geoserver.md) |
| Run a pilot and plan the cutover | [Cutover checklist](migrate/from-geoservices-rest.md#cutover-checklist) |
