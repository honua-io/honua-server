---
type: reference
title: "ADR-0008: Environment Variables as Primary Configuration"
description: "Uses ASP.NET Core __-delimited environment variables as the primary runtime configuration mechanism."
---
# ADR-0008: Environment Variables as Primary Configuration

## Status
Accepted

> **Amendment (2026-12-21):** Environment variables with `__` separators remain the primary configuration mechanism on `origin/trunk` (`ConnectionStrings__DefaultConnection`, `HONUA_ADMIN_PASSWORD`, `Limits__*`). Stale details below:
> - `Basemap__Provider` (`openfreemap`) has been removed; basemap tiles are configured dynamically via runtime settings (`DefaultBasemapUrl` / `BasemapToken`) and proxied at `/api/v1/admin/server/basemap/tiles/{z}/{x}/{y}`.
> - Several `Limits__*` names and defaults have drifted in `src/Honua.Core/Core/Configuration/LimitsOptions.cs` and `TileLimits.cs` (for example: `Limits__Query__MaxRecordCount` default `10000`, `Limits__Geometry__MaxVerticesPerGeometry` default `50000`, `Limits__Edits__MaxFeaturesPerEdit` default `500`, `Limits__Edits__MaxPayloadSize` default `26214400` / 25 MB, `Limits__Attachments__MaxAttachmentSize` default `5242880` / 5 MB, `Limits__Connections__MaxConcurrentQueries` default `200`, `Limits__Attachments__AllowedMimeTypes` default `image/*,application/pdf,text/plain,text/csv,application/json`). Check `LimitsOptions.cs` and `ConfigurationDocumentationService.cs` for authoritative keys and defaults.
> - Kubernetes examples below are historical; ECS Fargate through the CloudFormation install is the only certified deployment target.

## Context
Honua will primarily run in Docker containers. Configuration options:
- appsettings.json files
- Environment variables
- External config services (Consul, etc.)

## Decision
Environment variables are the primary configuration method. appsettings.json is for local development only.

**Key variables:**
```bash
# Connection & Security
ConnectionStrings__DefaultConnection  # Required
HONUA_ADMIN_PASSWORD                  # Optional (empty = no auth in dev)
Cors__AllowedOrigins__0               # Optional
Basemap__Provider                     # Optional (default: openfreemap)

# Resource Limits (Issue #63 - Shared limits configuration)
Limits__Query__MaxRecordCount         # Default: 2000, Range: 100-10000
Limits__Query__DefaultRecordCount     # Default: 1000, Range: 100+
Limits__Query__MaxOffset              # Default: 1000000, Range: 1000+
Limits__Query__QueryTimeout           # Default: 00:00:30, Range: 00:00:05+

Limits__Geometry__MaxVertices         # Default: 10000, Range: 1000+
Limits__Geometry__MaxPolygons         # Default: 100, Range: 1+
Limits__Geometry__MaxCoordinateValue  # Default: 180, Range: 0.1+

Limits__Edits__MaxPayloadSize         # Default: 10485760 (10MB), Range: 1MB+
Limits__Edits__MaxFeaturesPerRequest  # Default: 1000, Range: 1+
Limits__Edits__MaxAttachmentSize      # Default: 52428800 (50MB), Range: 1MB+

Limits__Attachments__AllowedMimeTypes # Default: "image/*,application/pdf"
Limits__Attachments__MaxFileCount     # Default: 10, Range: 1+

Limits__Tiles__MaxZoomLevel           # Default: 18, Range: 1-22
Limits__Tiles__CacheSize              # Default: 1073741824 (1GB), Range: 1MB+

Limits__Connections__MaxConcurrent    # Default: 100, Range: 1+
Limits__Connections__RequestTimeout   # Default: 00:01:00, Range: 00:00:05+
```

**Rationale:**
- Docker/K8s deployments use env vars natively
- Secrets can be injected without file mounts
- 12-factor app compliance
- No config file management in containers

## Consequences

### Positive
- Simple deployment (just set env vars)
- Works with Docker, K8s, cloud services
- Secrets never written to disk
- Easy to override per-environment

### Negative
- Long variable names with `__` separators
- No comments or documentation in config
- Must document all variables

### Notes
- ASP.NET Core maps `__` to `:` in config hierarchy
- Array items use `__0`, `__1`, etc.
- appsettings.json still works for local dev
