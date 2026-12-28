// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server;

public static partial class EndpointRegistry
{
    // Expression-bodied (computed) so it is a method, not a static field
    // initializer; this keeps `All` independent of cross-file static-init order.
    private static IReadOnlyList<EndpointDefinition> CatalogExtraEndpoints =>
    [
        new("GET", "/api/v1/exports/{exportId}/current.json"),
        new("HEAD", "/api/v1/exports/{exportId}/current.json"),
        new("GET", "/api/v1/exports/{exportId}/{version}/{fileName}"),
        new("HEAD", "/api/v1/exports/{exportId}/{version}/{fileName}"),

        // Data export
        new("GET", "/api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export"),

        // COG admin endpoints
        new("POST", "/api/v1/admin/cloud-rasters"),
        new("GET", "/api/v1/admin/cloud-rasters"),
        new("GET", "/api/v1/admin/cloud-rasters/{id}"),
        new("DELETE", "/api/v1/admin/cloud-rasters/{id}"),
        new("POST", "/api/v1/admin/cloud-rasters/{id}/refresh"),
        new("GET", "/api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{format}"),

        // Zarr admin endpoints
        new("POST", "/api/v1/admin/zarr-stores"),
        new("GET", "/api/v1/admin/zarr-stores"),
        new("GET", "/api/v1/admin/zarr-stores/{id}"),
        new("DELETE", "/api/v1/admin/zarr-stores/{id}"),
        new("POST", "/api/v1/admin/zarr-stores/{id}/refresh"),

        // Datacube tile rendering: Zarr coverage slice -> PNG map tile + plan/explain
        new("GET", "/api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}"),
        new("GET", "/api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}/plan"),
        new("GET", "/api/v1/datacubes/{layerId}/plan"),

        // Raster colormap catalogue
        new("GET", "/api/v1/raster/colormaps"),
        new("GET", "/api/v1/raster/colormaps/{colormapId}"),

        // STAC (SpatioTemporal Asset Catalog)
        new("GET", "/stac"),
        new("GET", "/stac/conformance"),
        new("GET", "/stac/openapi.json"),
        new("GET", "/stac/collections"),
        new("GET", "/stac/collections/{collectionId}"),
        new("GET", "/stac/collections/{collectionId}/items"),
        new("GET", "/stac/collections/{collectionId}/items/{itemId}"),
        new("GET", "/stac/queryables"),
        new("GET", "/stac/collections/{collectionId}/queryables"),
        new("GET", "/stac/search"),
        new("POST", "/stac/search"),

        // OGC SensorThings API (STA v1.1) read surface
        new("GET", "/sta/v1.1"),
        new("GET", "/sta/v1.1/Locations"),
        new("GET", "/sta/v1.1/Locations({id})"),
        new("GET", "/sta/v1.1/HistoricalLocations"),
        new("GET", "/sta/v1.1/HistoricalLocations({id})"),
        new("GET", "/sta/v1.1/FeaturesOfInterest"),
        new("GET", "/sta/v1.1/FeaturesOfInterest({id})"),
        new("POST", "/sta/v1.1/Things"),
        new("POST", "/sta/v1.1/Locations"),
        new("POST", "/sta/v1.1/HistoricalLocations"),
        new("POST", "/sta/v1.1/Sensors"),
        new("POST", "/sta/v1.1/ObservedProperties"),
        new("POST", "/sta/v1.1/FeaturesOfInterest"),
        new("PATCH", "/sta/v1.1/Things({id})"),
        new("DELETE", "/sta/v1.1/Things({id})"),
        new("PATCH", "/sta/v1.1/Locations({id})"),
        new("DELETE", "/sta/v1.1/Locations({id})"),
        new("PATCH", "/sta/v1.1/HistoricalLocations({id})"),
        new("DELETE", "/sta/v1.1/HistoricalLocations({id})"),
        new("PATCH", "/sta/v1.1/Datastreams({id})"),
        new("DELETE", "/sta/v1.1/Datastreams({id})"),
        new("PATCH", "/sta/v1.1/Sensors({id})"),
        new("DELETE", "/sta/v1.1/Sensors({id})"),
        new("PATCH", "/sta/v1.1/ObservedProperties({id})"),
        new("DELETE", "/sta/v1.1/ObservedProperties({id})"),
        new("PATCH", "/sta/v1.1/Observations({id})"),
        new("DELETE", "/sta/v1.1/Observations({id})"),
        new("PATCH", "/sta/v1.1/FeaturesOfInterest({id})"),
        new("DELETE", "/sta/v1.1/FeaturesOfInterest({id})"),
        new("GET", "/sta/v1.1/Things({id})/Locations"),
        new("GET", "/sta/v1.1/Things({id})/HistoricalLocations"),
        new("GET", "/sta/v1.1/Locations({id})/Things"),
        new("GET", "/sta/v1.1/Locations({id})/HistoricalLocations"),
        new("GET", "/sta/v1.1/HistoricalLocations({id})/Thing"),
        new("GET", "/sta/v1.1/HistoricalLocations({id})/Locations"),
        new("GET", "/sta/v1.1/Observations({id})/FeatureOfInterest"),
        new("GET", "/sta/v1.1/FeaturesOfInterest({id})/Observations"),
        new("GET", "/sta/v1.1/Things"),
        new("GET", "/sta/v1.1/Things({id})"),
        new("GET", "/sta/v1.1/Sensors"),
        new("GET", "/sta/v1.1/Sensors({id})"),
        new("GET", "/sta/v1.1/ObservedProperties"),
        new("GET", "/sta/v1.1/ObservedProperties({id})"),
        new("GET", "/sta/v1.1/Datastreams"),
        new("GET", "/sta/v1.1/Datastreams({id})"),
        new("GET", "/sta/v1.1/Datastreams({id})/Observations"),
        new("GET", "/sta/v1.1/Observations"),
        new("GET", "/sta/v1.1/Observations({id})"),

        new("GET", "/sta/v1.1/Things({id})/Datastreams"),
        new("GET", "/sta/v1.1/Sensors({id})/Datastreams"),
        new("GET", "/sta/v1.1/ObservedProperties({id})/Datastreams"),
        new("GET", "/sta/v1.1/Datastreams({id})/Thing"),
        new("GET", "/sta/v1.1/Datastreams({id})/Sensor"),
        new("GET", "/sta/v1.1/Datastreams({id})/ObservedProperty"),
        new("GET", "/sta/v1.1/Observations({id})/Datastream"),

        // OGC SensorThings API (STA v1.1) Phase 2 ingest + Phase 3 streaming
        new("POST", "/sta/v1.1/Observations"),
        new("POST", "/sta/v1.1/Datastreams({id})/Observations"),
        new("POST", "/sta/v1.1/Datastreams"),
        new("GET", "/sta/v1.1/ObservationsStream"),
        new("GET", "/sta/v1.1/{**resourcePath}"),
        new("POST", "/sta/v1.1/{**resourcePath}"),
        new("PUT", "/sta/v1.1/{**resourcePath}"),
        new("PATCH", "/sta/v1.1/{**resourcePath}"),
        new("DELETE", "/sta/v1.1/{**resourcePath}"),

        // MCP operator surface — JSON-RPC dispatch over a single route.
        // Streamable-HTTP transport adds the SSE GET stream and the
        // session-termination DELETE alongside the POST dispatcher.
        new("POST", "/mcp"),
        new("GET", "/mcp"),
        new("DELETE", "/mcp"),
        // RFC 9728 protected-resource metadata for the /mcp resource. Mapped
        // only when Oidc:McpAuthorizationProviders names a configured provider.
        new("GET", "/.well-known/oauth-protected-resource/mcp"),

        // Spec plan / apply engine.
        new("POST", "/v1/spec/validate"),
        new("POST", "/v1/spec/plan"),
        new("POST", "/v1/spec/apply"),
        new("POST", "/v1/spec/cancel"),
        new("GET", "/v1/spec/artifact/{hash}"),

        // Analysis content HTTP surface.
        new("POST", "/api/v1/analysis/content/definitions"),
        new("GET", "/api/v1/analysis/content/definitions"),
        new("GET", "/api/v1/analysis/content/definitions/{definitionId}"),
        new("GET", "/api/v1/analysis/content/definitions/{definitionId}/versions/latest"),
        new("GET", "/api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}"),
        new("POST", "/api/v1/analysis/content/definitions/{definitionId}/versions"),
        new("POST", "/api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/estimate"),
        new("POST", "/api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/preview"),
        new("POST", "/api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/runs"),
        new("POST", "/api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/reruns"),
        new("GET", "/api/v1/analysis/artifacts/{artifactId}"),
        new("GET", "/api/v1/analysis/jobs/{jobId}/logs"),
        new("GET", "/api/v1/analysis/jobs/{jobId}/failure"),

        // Analysis report HTTP surface.
        new("GET", "/api/v1/analysis/reports/{jobId}"),
        new("GET", "/api/v1/analysis/reports/{jobId}/render"),

        // Cloud-optimized HDF5 / NetCDF4 multidimensional coverage admin and public scan endpoints.
        new("POST", "/api/v1/admin/multidim-coverages"),
        new("GET", "/api/v1/admin/multidim-coverages"),
        new("GET", "/api/v1/admin/multidim-coverages/{id}"),
        new("DELETE", "/api/v1/admin/multidim-coverages/{id}"),
        new("POST", "/api/v1/admin/multidim-coverages/{id}/refresh"),
        new("GET", "/api/v1/admin/multidim-coverages/jobs/{jobId}"),
        new("GET", "/api/v1/datacubes/{layerId}/scan"),

        // Federated-query source configuration and query-plan inspection.
        new("GET", "/api/v1/admin/federation/sources"),
        new("GET", "/api/v1/admin/federation/sources/{id}/plan"),
    ];
}
