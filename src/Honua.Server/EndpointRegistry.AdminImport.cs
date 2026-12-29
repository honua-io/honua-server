// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server;

public static partial class EndpointRegistry
{
    // Expression-bodied (computed) so it is a method, not a static field
    // initializer; this keeps `All` independent of cross-file static-init order.
    private static IReadOnlyList<EndpointDefinition> AdminImportEndpoints =>
    [
        // Compatibility import routes retained for clients that used the plural resource name.
        new("POST", "/api/v1/admin/imports"),
        new("GET", "/api/v1/admin/imports/jobs"),
        new("GET", "/api/v1/admin/imports/jobs/{jobId}"),
        new("POST", "/api/v1/admin/imports/jobs/{jobId}/cancel"),

        // v1 admin import endpoints (primary)
        new("GET", "/api/v1/admin/coordinate-systems"),
        new("GET", "/api/v1/admin/import/formats"),
        new("POST", "/api/v1/admin/import/formats"),
        new("PUT", "/api/v1/admin/import/formats"),
        new("DELETE", "/api/v1/admin/import/formats"),
        new("PATCH", "/api/v1/admin/import/formats"),
        new("POST", "/api/v1/admin/import/preview"),
        new("GET", "/api/v1/admin/import/preview"),
        new("PUT", "/api/v1/admin/import/preview"),
        new("DELETE", "/api/v1/admin/import/preview"),
        new("PATCH", "/api/v1/admin/import/preview"),
        new("POST", "/api/v1/admin/import/preview-url"),
        new("GET", "/api/v1/admin/import/preview-url"),
        new("PUT", "/api/v1/admin/import/preview-url"),
        new("DELETE", "/api/v1/admin/import/preview-url"),
        new("PATCH", "/api/v1/admin/import/preview-url"),
        new("POST", "/api/v1/admin/import/upload"),
        new("GET", "/api/v1/admin/import/upload"),
        new("PUT", "/api/v1/admin/import/upload"),
        new("DELETE", "/api/v1/admin/import/upload"),
        new("PATCH", "/api/v1/admin/import/upload"),
        new("POST", "/api/v1/admin/import/upload-url"),
        new("GET", "/api/v1/admin/import/upload-url"),
        new("PUT", "/api/v1/admin/import/upload-url"),
        new("DELETE", "/api/v1/admin/import/upload-url"),
        new("PATCH", "/api/v1/admin/import/upload-url"),
        new("POST", "/api/v1/admin/import/upload-object"),
        new("GET", "/api/v1/admin/import/upload-object"),
        new("PUT", "/api/v1/admin/import/upload-object"),
        new("DELETE", "/api/v1/admin/import/upload-object"),
        new("PATCH", "/api/v1/admin/import/upload-object"),
        new("GET", "/api/v1/admin/import/uploads/{uploadId}/progress"),
        new("POST", "/api/v1/admin/import/uploads/{uploadId}/progress"),
        new("PUT", "/api/v1/admin/import/uploads/{uploadId}/progress"),
        new("DELETE", "/api/v1/admin/import/uploads/{uploadId}/progress"),
        new("PATCH", "/api/v1/admin/import/uploads/{uploadId}/progress"),
        new("POST", "/api/v1/admin/import/uploads/{uploadId}/cancel"),
        new("GET", "/api/v1/admin/import/uploads/{uploadId}/cancel"),
        new("PUT", "/api/v1/admin/import/uploads/{uploadId}/cancel"),
        new("DELETE", "/api/v1/admin/import/uploads/{uploadId}/cancel"),
        new("PATCH", "/api/v1/admin/import/uploads/{uploadId}/cancel"),
        new("GET", "/api/v1/admin/import/uploads"),
        new("POST", "/api/v1/admin/import/uploads"),
        new("PUT", "/api/v1/admin/import/uploads"),
        new("DELETE", "/api/v1/admin/import/uploads"),
        new("PATCH", "/api/v1/admin/import/uploads"),
        new("GET", "/api/v1/admin/import/jobs/{jobId}"),
        new("POST", "/api/v1/admin/import/jobs/{jobId}"),
        new("PUT", "/api/v1/admin/import/jobs/{jobId}"),
        new("DELETE", "/api/v1/admin/import/jobs/{jobId}"),
        new("PATCH", "/api/v1/admin/import/jobs/{jobId}"),
        new("POST", "/api/v1/admin/import/jobs/{jobId}/cancel"),
        new("GET", "/api/v1/admin/import/jobs/{jobId}/cancel"),
        new("PUT", "/api/v1/admin/import/jobs/{jobId}/cancel"),
        new("DELETE", "/api/v1/admin/import/jobs/{jobId}/cancel"),
        new("PATCH", "/api/v1/admin/import/jobs/{jobId}/cancel"),
        new("GET", "/api/v1/admin/import/jobs"),
        new("POST", "/api/v1/admin/import/jobs"),
        new("PUT", "/api/v1/admin/import/jobs"),
        new("DELETE", "/api/v1/admin/import/jobs"),
        new("PATCH", "/api/v1/admin/import/jobs"),
        new("GET", "/api/v1/admin/import/limits"),
        new("POST", "/api/v1/admin/import/limits"),
        new("PUT", "/api/v1/admin/import/limits"),
        new("DELETE", "/api/v1/admin/import/limits"),
        new("PATCH", "/api/v1/admin/import/limits"),
        new("POST", "/api/v1/admin/import/scan"),
        new("GET", "/api/v1/admin/import/reports"),
        new("GET", "/api/v1/admin/import/reports/{reportId}"),
        new("GET", "/api/v1/admin/import/reports/{reportId}/rows"),
        new("GET", "/api/v1/admin/import/reports/{reportId}/rejected-rows"),
        new("POST", "/api/v1/admin/import/reports/{reportId}/acknowledge"),
        new("GET", "/api/v1/admin/import/attention"),

        // v1 admin GSR migration evidence endpoints
        new("GET", "/api/v1/admin/import/geoservices-rest/migrations"),
        new("POST", "/api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest"),
        new("GET", "/api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest"),
        new("POST", "/api/v1/admin/import/geoservices-rest/migrations/{runId}/parity"),
        new("GET", "/api/v1/admin/import/geoservices-rest/migrations/{runId}/parity"),

        // v1 admin toolbox translation lane
        new("POST", "/api/v1/admin/import/toolbox/translation/validate"),

        // v1 admin import endpoints (Geoservices)
        new("POST", "/api/v1/admin/import/geoservices/discover"),
        new("POST", "/api/v1/admin/import/geoservices/start"),
        new("GET", "/api/v1/admin/import/geoservices/jobs/{jobId}"),
        new("POST", "/api/v1/admin/import/geoservices/jobs/{jobId}/cancel"),
        new("GET", "/api/v1/admin/import/geoservices/jobs"),

        // v1 admin footprint-driven batch import orchestration
        new("POST", "/api/v1/admin/import/migrations"),
        new("GET", "/api/v1/admin/import/migrations/{batchId}"),

        // v1 admin import endpoints (Raster)
        new("POST", "/api/v1/admin/import/raster"),
        new("POST", "/api/v1/admin/import/raster/staged"),
        new("GET", "/api/v1/admin/import/raster/jobs/{jobId}"),
        new("POST", "/api/v1/admin/import/raster/jobs/{jobId}/cancel"),
        new("GET", "/api/v1/admin/import/raster/formats"),
        new("DELETE", "/api/v1/admin/import/raster/{rasterId}"),
        new("PATCH", "/api/v1/admin/import/raster/{rasterId}"),

        // v1 admin migration performance evidence endpoints
        new("GET", "/api/v1/admin/migration/performance-evidence/latest"),
        new("GET", "/api/v1/admin/migration/performance-evidence/history"),
        new("GET", "/api/v1/admin/migration/performance-evidence/{evidenceId}"),

        // v1 admin import endpoints (GeoServer)
        new("POST", "/api/v1/admin/import/geoserver/discover"),
        new("POST", "/api/v1/admin/import/geoserver/start"),
        new("GET", "/api/v1/admin/import/geoserver/jobs/{jobId}"),
        new("POST", "/api/v1/admin/import/geoserver/jobs/{jobId}/cancel"),
        new("GET", "/api/v1/admin/import/geoserver/jobs"),

        // v1 admin import endpoints (OGC API Features)
        new("POST", "/api/v1/admin/import/ogc-api-features/collection"),
        // v1 admin import endpoints (OGC WFS)
        new("POST", "/api/v1/admin/import/ogc-wfs/start"),
        // v1 admin import endpoints (OGC Coverages - GeoTIFF/COG)
        new("POST", "/api/v1/admin/import/ogc/coverages/import"),

        // v1 admin import endpoints (legacy OGC WCS)
        new("POST", "/api/v1/admin/import/ogc-wcs/import"),

        // v1 admin resumable upload sessions
        new("POST", "/api/v1/admin/upload-sessions"),
        new("GET", "/api/v1/admin/upload-sessions/{sessionId}"),
        new("PUT", "/api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}"),
        new("POST", "/api/v1/admin/upload-sessions/{sessionId}/complete"),
        new("DELETE", "/api/v1/admin/upload-sessions/{sessionId}"),

        // v1 admin GeoServer migration run orchestration endpoints
        new("GET", "/api/v1/admin/migration/runs"),
        new("POST", "/api/v1/admin/migration/runs"),
        new("GET", "/api/v1/admin/migration/runs/{runId}"),
        new("GET", "/api/v1/admin/migration/runs/{runId}/evidence-pack"),
        new("GET", "/api/v1/admin/migration/runs/{runId}/scorecard"),
        new("POST", "/api/v1/admin/migration/runs/{runId}/complete"),
        new("POST", "/api/v1/admin/migration/runs/{runId}/scorecard"),
        new("POST", "/api/v1/admin/migration/runs/{runId}/cancel"),

        // v1 admin import endpoints (OGC WMTS tile cache export)
        new("POST", "/api/v1/admin/import/ogc-tiles/export"),

        // GSR tile/vector-tile cache package import + serving binding
        new("POST", "/api/v1/admin/import/tile-package"),
        new("GET", "/tiles/imported/{tileCacheId}"),
        new("GET", "/tiles/imported/{tileCacheId}/{z}/{x}/{y}"),
    ];
}
