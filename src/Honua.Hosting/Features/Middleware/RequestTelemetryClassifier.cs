// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http.Features;

namespace Honua.Infrastructure.Middleware;

internal static class RequestTelemetryClassifier
{
    internal const string OperationItemKey = "__honua.telemetry.operation";

    private const string PMTilesProxyPathPrefix = "/api/v1/tiles/pmtiles";
    private const string HostedScenePathPrefix = "/scenes";
    private const string HostedSceneProtocol = "Scene-3DTiles";
    private const string OpenUsdProtocol = "openusd";
    private const string OgcEdrProtocol = "OGC-EDR";
    private const string GeocodeServerProtocol = "GeocodeServer";

    // The gRPC status is captured inside gRPC-Web because those trailers are gone before the outer latency recorder runs.
    internal const string GrpcStatusItemKey = "__honua.telemetry.grpc-status";

    private const string McpPath = "/mcp";
    private const string GrpcServicePathPrefix = "/geospatial.v1.";
    private const string GrpcHealthPathPrefix = "/grpc.health.v1.";
    private const string GrpcStatusHeader = "grpc-status";
    private const string UnknownOperation = "unknown";
    internal const int ClientClosedRequestStatusCode = 499;

    internal static string? ResolveProtocol(PathString path)
    {
        var value = path.Value ?? string.Empty;

        // gRPC routes are "/<package>.<Service>/<Method>" and MCP is the single "/mcp" route; both
        // are serving-plane protocols whose samples would otherwise be dropped as unclassified.
        if (value.StartsWith(GrpcServicePathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Grpc;
        }

        if (value.StartsWith(GrpcHealthPathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Health;
        }

        if (StartsWithPathSegment(value, McpPath))
        {
            return HonuaTelemetry.Protocols.Mcp;
        }

        if (value.StartsWith("/rest/services/Utilities/PrintingTools/GPServer", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.PrintingTools;
        }

        // Check the PMTiles range-proxy surface before the broader "/admin" /
        // "/tiles" fallbacks below so range traffic is tagged as PMTiles instead
        // of being silently dropped or absorbed into the FeatureServer bucket.
        if (StartsWithPathSegment(value, PMTilesProxyPathPrefix))
        {
            return HonuaTelemetry.Protocols.PMTiles;
        }

        if (StartsWithPathSegment(value, "/terrain"))
        {
            return HonuaTelemetry.Protocols.Terrain;
        }

        if (StartsWithPathSegment(value, HostedScenePathPrefix))
        {
            return value.Contains("/exports/openusd/", StringComparison.OrdinalIgnoreCase)
                ? OpenUsdProtocol
                : HostedSceneProtocol;
        }

        if (StartsWithPathSegment(value, "/ogc/tiles"))
        {
            return HonuaTelemetry.Protocols.OgcTiles;
        }

        if (StartsWithPathSegment(value, "/ogc/maps"))
        {
            return HonuaTelemetry.Protocols.OgcMaps;
        }

        if (StartsWithPathSegment(value, "/ogc/coverages"))
        {
            return HonuaTelemetry.Protocols.OgcCoverages;
        }

        if (StartsWithPathSegment(value, "/ogc/processes"))
        {
            return HonuaTelemetry.Protocols.OgcProcesses;
        }

        if (StartsWithPathSegment(value, "/ogc/records"))
        {
            return HonuaTelemetry.Protocols.OgcRecords;
        }

        if (StartsWithPathSegment(value, "/ogc/geovolumes"))
        {
            return HonuaTelemetry.Protocols.OgcGeoVolumes;
        }

        if (StartsWithPathSegment(value, "/wps"))
        {
            return HonuaTelemetry.Protocols.Wps20;
        }

        if (StartsWithPathSegment(value, "/wfs"))
        {
            return HonuaTelemetry.Protocols.Wfs20;
        }

        if (StartsWithPathSegment(value, "/stac"))
        {
            return HonuaTelemetry.Protocols.Stac;
        }

        if (StartsWithPathSegment(value, "/sta"))
        {
            return HonuaTelemetry.Protocols.SensorThings;
        }

        if (StartsWithPathSegment(value, "/edr"))
        {
            return OgcEdrProtocol;
        }

        if (value.StartsWith("/ogc/services/", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("/wmts", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.OgcTiles;
        }

        if (value.StartsWith("/ogc/services/", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("/wms", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.OgcMaps;
        }

        if (value.StartsWith("/ogc/services/", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("/wcs", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Wcs20;
        }

        if (StartsWithPathSegment(value, "/ogc/wcs"))
        {
            return HonuaTelemetry.Protocols.Wcs20;
        }

        if (value.StartsWith("/rest/services/", StringComparison.OrdinalIgnoreCase) &&
            value.Contains("/MapServer/", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("/wmts", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.OgcTiles;
        }

        if (value.StartsWith("/rest/services/", StringComparison.OrdinalIgnoreCase) &&
            value.Contains("/MapServer/", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("/wms", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.OgcMaps;
        }

        if (value.StartsWith("/rest/services/", StringComparison.OrdinalIgnoreCase) &&
            value.Contains("/ImageServer/", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("/wcs", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Wcs20;
        }

        if (value.Contains("/GeometryServer", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.GeometryService;
        }

        if (value.Contains("/NAServer", StringComparison.OrdinalIgnoreCase) ||
            IsRoutingRestPath(value))
        {
            return HonuaTelemetry.Protocols.NAServer;
        }

        if (value.Contains("/GPServer", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.GPServer;
        }

        if (ContainsPathSegment(value, "/GeocodeServer"))
        {
            return GeocodeServerProtocol;
        }

        if (value.Contains("/ImageServer", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.ImageServer;
        }

        if (value.Contains("/VectorTileServer", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.VectorTileServer;
        }

        if (value.Contains("/MapServer", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.MapServer;
        }

        if (value.Contains("/FeatureServer", StringComparison.OrdinalIgnoreCase) ||
            StartsWithPathSegment(value, "/tiles"))
        {
            return HonuaTelemetry.Protocols.FeatureServer;
        }

        if (StartsWithPathSegment(value, "/ogc/features") ||
            StartsWithPathSegment(value, "/collections"))
        {
            return HonuaTelemetry.Protocols.OgcFeatures;
        }

        if (StartsWithPathSegment(value, "/odata"))
        {
            return HonuaTelemetry.Protocols.OData;
        }

        if (value.StartsWith("/import", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Import;
        }

        if (value.Contains("/admin", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Admin;
        }

        if (value.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("/alive", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Health;
        }

        if (value.Contains("/metrics", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Monitoring;
        }

        if (value.Contains("/streaming", StringComparison.OrdinalIgnoreCase))
        {
            return HonuaTelemetry.Protocols.Streaming;
        }

        return null;
    }

    // Every GeometryServer operation route is named here, so that none is classified with the
    // service description. A test keeps this list equal to the mapped routes.
    private static readonly string[] _geometryServiceOperations =
    [
        "areasAndLengths", "autoComplete", "buffer", "clip", "convexHull", "cut", "densify",
        "difference", "distance", "findTransformations", "fromGeoCoordinateString", "generalize",
        "intersect", "labelPoints", "lengths", "offset", "project", "relation", "reshape",
        "simplify", "toGeoCoordinateString", "trimExtend", "union",
    ];

    internal static bool IsGeometryServiceOperation(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        return path.Contains("/GeometryServer", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ResolveGeometryServiceOperation(path), "metadata", StringComparison.Ordinal);
    }

    private static string ResolveGeometryServiceOperation(string path)
    {
        var segment = path.AsSpan().TrimEnd('/');
        segment = segment[(segment.LastIndexOf('/') + 1)..];
        foreach (var operation in _geometryServiceOperations)
        {
            if (segment.Equals(operation, StringComparison.OrdinalIgnoreCase))
            {
                return operation;
            }
        }

        return "metadata";
    }

    private const string RoutePathSuffix = "/routing/route";
    private const string TravelTimeAreasPathSuffix = "/routing/travel-time-areas";

    private static bool IsRoutingRestPath(string path)
    {
        var trimmed = path.TrimEnd('/');
        return trimmed.EndsWith(RoutePathSuffix, StringComparison.OrdinalIgnoreCase) ||
               trimmed.EndsWith(TravelTimeAreasPathSuffix, StringComparison.OrdinalIgnoreCase);
    }

    // The analytics routes use kebab-case on OGC API Features; the camelCase forms are kept for
    // callers that address them by their FeatureServer operation names.
    private static string? ResolveOgcFeaturesAnalyticsOperation(string path)
    {
        if (path.Contains("/clusters", StringComparison.OrdinalIgnoreCase))
        {
            return "queryClusters";
        }

        if (path.Contains("/spatialJoin", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/spatial-join", StringComparison.OrdinalIgnoreCase))
        {
            return "spatialJoin";
        }

        if (path.Contains("/bufferAggregate", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/buffer-aggregate", StringComparison.OrdinalIgnoreCase))
        {
            return "queryBufferAggregate";
        }

        if (path.Contains("/density", StringComparison.OrdinalIgnoreCase))
        {
            return "queryDensity";
        }

        return path.EndsWith("/aggregate", StringComparison.OrdinalIgnoreCase) ? "aggregate" : null;
    }

    internal static string? ResolveOperation(HttpContext context)
    {
        if (context.Items.TryGetValue(OperationItemKey, out var operation) &&
            operation is string operationName &&
            !string.IsNullOrWhiteSpace(operationName))
        {
            return operationName;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var method = context.Request.Method;

        if (path.StartsWith(GrpcServicePathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return ResolveGrpcOperation(context);
        }

        if (StartsWithPathSegment(path, McpPath))
        {
            return ResolveMcpOperation(method);
        }

        if (StartsWithPathSegment(path, PMTilesProxyPathPrefix))
        {
            return string.Equals(method, HttpMethods.Head, StringComparison.OrdinalIgnoreCase)
                ? "pmtiles.head"
                : "pmtiles.range";
        }

        if (StartsWithPathSegment(path, "/terrain"))
        {
            return path.EndsWith("/tile.json", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/layer.json", StringComparison.OrdinalIgnoreCase)
                ? "terrain.metadata"
                : "terrain.tile";
        }

        if (StartsWithPathSegment(path, HostedScenePathPrefix))
        {
            if (path.EndsWith("/exports/openusd/stage.usda", StringComparison.OrdinalIgnoreCase))
            {
                return "scene.openusd.manifest";
            }

            if (path.EndsWith("/tileset.json", StringComparison.OrdinalIgnoreCase))
            {
                return "scene.tileset";
            }

            if (path.EndsWith("/access-envelope", StringComparison.OrdinalIgnoreCase))
            {
                return "scene.access-envelope";
            }

            return "scene.asset";
        }

        if (path.StartsWith("/rest/services/Utilities/PrintingTools/GPServer", StringComparison.OrdinalIgnoreCase))
        {
            return ResolvePrintingToolsOperation(path);
        }

        if (path.Contains("/NAServer", StringComparison.OrdinalIgnoreCase) ||
            IsRoutingRestPath(path))
        {
            return ResolveRoutingOperation(path);
        }

        if (path.Contains("/GPServer", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveGpServerOperation(context, path);
        }

        if (StartsWithPathSegment(path, "/wps"))
        {
            return ResolveWpsOperation(GetQueryOption(context, "request"));
        }

        if (StartsWithPathSegment(path, "/wfs"))
        {
            return ResolveQueryRequestOperation(context, "wfs");
        }

        if (path.StartsWith("/ogc/services/", StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith("/wmts", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveMapServerOgcOperation(context, "wmts");
        }

        if (path.StartsWith("/ogc/services/", StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith("/wms", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveMapServerOgcOperation(context, "wms");
        }

        if ((path.StartsWith("/ogc/services/", StringComparison.OrdinalIgnoreCase) &&
             path.EndsWith("/wcs", StringComparison.OrdinalIgnoreCase)) ||
            StartsWithPathSegment(path, "/ogc/wcs"))
        {
            return ResolveQueryRequestOperation(context, "wcs");
        }

        if (path.Contains("/FeatureServer", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("/queryRelatedRecords", StringComparison.OrdinalIgnoreCase))
            {
                return "related";
            }

            if (path.Contains("/applyEdits", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/addFeatures", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/updateFeatures", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/deleteFeatures", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/append", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/calculate", StringComparison.OrdinalIgnoreCase))
            {
                return "edit";
            }

            if (path.Contains("/generateRenderer", StringComparison.OrdinalIgnoreCase))
            {
                return "renderer";
            }

            if (path.Contains("/queryTopFeatures", StringComparison.OrdinalIgnoreCase))
            {
                return "queryTopFeatures";
            }

            if (path.Contains("/queryDateBins", StringComparison.OrdinalIgnoreCase))
            {
                return "queryDateBins";
            }

            if (path.Contains("/queryBins", StringComparison.OrdinalIgnoreCase))
            {
                return "queryBins";
            }

            if (path.Contains("/getEstimates", StringComparison.OrdinalIgnoreCase))
            {
                return "getEstimates";
            }

            if (path.Contains("/queryDomains", StringComparison.OrdinalIgnoreCase))
            {
                return "queryDomains";
            }

            if (path.Contains("/relationships", StringComparison.OrdinalIgnoreCase))
            {
                return "relationships";
            }

            if (path.Contains("/validateSQL", StringComparison.OrdinalIgnoreCase))
            {
                return "validateSQL";
            }

            if (path.Contains("/queryH3", StringComparison.OrdinalIgnoreCase))
            {
                return "queryH3";
            }

            if (path.Contains("/queryClusters", StringComparison.OrdinalIgnoreCase))
            {
                return "queryClusters";
            }

            if (path.Contains("/spatialJoin", StringComparison.OrdinalIgnoreCase))
            {
                return "spatialJoin";
            }

            if (path.Contains("/queryBufferAggregate", StringComparison.OrdinalIgnoreCase))
            {
                return "queryBufferAggregate";
            }

            if (path.Contains("/queryDensity", StringComparison.OrdinalIgnoreCase))
            {
                return "queryDensity";
            }

            if (path.Contains("/createReplica", StringComparison.OrdinalIgnoreCase))
            {
                return "createReplica";
            }

            if (path.Contains("/extractChanges", StringComparison.OrdinalIgnoreCase))
            {
                return "extractChanges";
            }

            if (path.Contains("/synchronizeReplica", StringComparison.OrdinalIgnoreCase))
            {
                return "synchronizeReplica";
            }

            if (path.Contains("/unRegisterReplica", StringComparison.OrdinalIgnoreCase))
            {
                return "unRegisterReplica";
            }

            if (path.Contains("/replicas/", StringComparison.OrdinalIgnoreCase) &&
                path.Contains("/conflicts/", StringComparison.OrdinalIgnoreCase))
            {
                return "replicaConflictReceipt";
            }

            if (path.Contains("/replicas/", StringComparison.OrdinalIgnoreCase))
            {
                return "replicaInfo";
            }

            if (path.Contains("/replicas", StringComparison.OrdinalIgnoreCase))
            {
                return "replicas";
            }

            if (path.Contains("/attachments", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/addAttachment", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/updateAttachment", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/deleteAttachments", StringComparison.OrdinalIgnoreCase))
            {
                return "attachments";
            }

            if (path.Contains("/query", StringComparison.OrdinalIgnoreCase))
            {
                return "query";
            }

            return "metadata";
        }

        if (path.Contains("/MapServer", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("/export", StringComparison.OrdinalIgnoreCase))
            {
                return "export";
            }

            if (path.Contains("/generateKml", StringComparison.OrdinalIgnoreCase))
            {
                return "generateKml";
            }

            if (path.Contains("/identify", StringComparison.OrdinalIgnoreCase))
            {
                return "identify";
            }

            if (path.Contains("/legend", StringComparison.OrdinalIgnoreCase))
            {
                return "legend";
            }

            if (path.Contains("/find", StringComparison.OrdinalIgnoreCase))
            {
                return "find";
            }

            if (path.Contains("/tile/", StringComparison.OrdinalIgnoreCase))
            {
                return "tile";
            }

            if (path.Contains("/WMTS", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveMapServerOgcOperation(context, "wmts");
            }

            if (path.Contains("/WMS", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveMapServerOgcOperation(context, "wms");
            }

            if (path.Contains("/query", StringComparison.OrdinalIgnoreCase))
            {
                return "query";
            }

            return "metadata";
        }

        if (path.Contains("/ImageServer", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("/WCS", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveQueryRequestOperation(context, "wcs");
            }

            if (path.Contains("/exportImage", StringComparison.OrdinalIgnoreCase))
            {
                return "exportImage";
            }

            if (path.Contains("/identify", StringComparison.OrdinalIgnoreCase))
            {
                return "identify";
            }

            if (path.Contains("/tile/", StringComparison.OrdinalIgnoreCase))
            {
                return "tile";
            }

            if (path.Contains("/computeStatisticsHistograms", StringComparison.OrdinalIgnoreCase))
            {
                return "computeStatisticsHistograms";
            }

            if (path.Contains("/computeClassStatistics", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/computeClass", StringComparison.OrdinalIgnoreCase))
            {
                return "computeClassStatistics";
            }

            if (path.Contains("/legend", StringComparison.OrdinalIgnoreCase))
            {
                return "legend";
            }

            if (path.Contains("/query", StringComparison.OrdinalIgnoreCase))
            {
                return "query";
            }

            return "metadata";
        }

        if (path.Contains("/GeometryServer", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveGeometryServiceOperation(path);
        }

        if (StartsWithPathSegment(path, "/tiles"))
        {
            return "tile";
        }

        if (StartsWithPathSegment(path, "/stac"))
        {
            return ResolveStacOperation(path, method);
        }

        if (StartsWithPathSegment(path, "/sta"))
        {
            return ResolveSensorThingsOperation(path, method);
        }

        if (StartsWithPathSegment(path, "/edr"))
        {
            return ResolveOgcEdrOperation(path);
        }

        if (ContainsPathSegment(path, "/GeocodeServer"))
        {
            return ResolveGeocodeServerOperation(path);
        }

        if (StartsWithPathSegment(path, "/odata"))
        {
            if (string.Equals(path, "/odata", StringComparison.OrdinalIgnoreCase))
            {
                return "service_document";
            }

            if (path.EndsWith("/$metadata", StringComparison.OrdinalIgnoreCase))
            {
                return "metadata";
            }

            if (path.Contains("/$batch", StringComparison.OrdinalIgnoreCase))
            {
                return "batch";
            }

            if (path.Contains("/$apply", StringComparison.OrdinalIgnoreCase))
            {
                return "aggregate";
            }

            if (path.Contains("/$search", StringComparison.OrdinalIgnoreCase))
            {
                return "search";
            }

            if (HasQueryOption(context, "$apply"))
            {
                return "aggregate";
            }

            if (HasQueryOption(context, "$search"))
            {
                return "search";
            }

            if (path.Contains("/Layers", StringComparison.OrdinalIgnoreCase))
            {
                return "layers";
            }

            if (path.Contains("/Features", StringComparison.OrdinalIgnoreCase))
            {
                return method.ToUpperInvariant() switch
                {
                    "POST" => "create",
                    "PATCH" => "update",
                    "PUT" => "update",
                    "DELETE" => "delete",
                    _ => "query"
                };
            }
        }

        if (StartsWithPathSegment(path, "/ogc/features") ||
            StartsWithPathSegment(path, "/collections"))
        {
            return ResolveOgcFeaturesOperation(path, method);
        }

        if (StartsWithPathSegment(path, "/ogc/records"))
        {
            return ResolveOgcRecordsOperation(path);
        }

        if (StartsWithPathSegment(path, "/ogc/geovolumes"))
        {
            return ResolveOgcGeoVolumesOperation(path);
        }

        if (StartsWithPathSegment(path, "/ogc/coverages"))
        {
            if (string.Equals(path, "/ogc/coverages", StringComparison.OrdinalIgnoreCase))
            {
                return "landing";
            }

            if (path.EndsWith("/conformance", StringComparison.OrdinalIgnoreCase))
            {
                return "conformance";
            }

            if (path.EndsWith("/api", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/openapi.json", StringComparison.OrdinalIgnoreCase))
            {
                return "api";
            }

            if (path.EndsWith("/collections", StringComparison.OrdinalIgnoreCase))
            {
                return "collections";
            }

            if (path.EndsWith("/schema", StringComparison.OrdinalIgnoreCase))
            {
                return "schema";
            }

            if (path.EndsWith("/coverage", StringComparison.OrdinalIgnoreCase))
            {
                return "coverage";
            }

            return "collection";
        }

        if (StartsWithPathSegment(path, "/ogc/tiles"))
        {
            return "tiles";
        }

        if (StartsWithPathSegment(path, "/ogc/maps"))
        {
            return "map";
        }

        if (StartsWithPathSegment(path, "/ogc/processes"))
        {
            return ResolveOgcProcessesOperation(path, method);
        }

        if (path.Contains("/streaming", StringComparison.OrdinalIgnoreCase) &&
            !path.Contains("/metrics", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("/sessions", StringComparison.OrdinalIgnoreCase))
            {
                return "sessions";
            }

            return "stream";
        }

        return null;
    }

    private static string ResolveRoutingOperation(string path)
    {
        var trimmed = path.TrimEnd('/');
        if (trimmed.EndsWith(RoutePathSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return "solveRoute";
        }

        if (trimmed.EndsWith(TravelTimeAreasPathSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return "solveTravelTimeAreas";
        }

        if (path.Contains("/solveClosestFacility", StringComparison.OrdinalIgnoreCase))
        {
            return "solveClosestFacility";
        }

        if (path.Contains("/solveServiceArea", StringComparison.OrdinalIgnoreCase))
        {
            return "solveServiceArea";
        }

        if (path.Contains("/FindRoutes/execute", StringComparison.OrdinalIgnoreCase))
        {
            return "solveRoute";
        }

        if (path.Contains("/GenerateServiceAreas/execute", StringComparison.OrdinalIgnoreCase))
        {
            return "solveServiceArea";
        }

        if (path.Contains("/solve", StringComparison.OrdinalIgnoreCase))
        {
            return "solveRoute";
        }

        var naServerIndex = path.IndexOf("/NAServer", StringComparison.OrdinalIgnoreCase);
        if (naServerIndex >= 0)
        {
            var suffix = path[(naServerIndex + "/NAServer".Length)..];
            if (!string.IsNullOrWhiteSpace(suffix) && suffix != "/")
            {
                return "layerInfo";
            }
        }

        return "serviceInfo";
    }

    private static string ResolveGpServerOperation(HttpContext context, string path)
    {
        if (path.Contains("/jobs/", StringComparison.OrdinalIgnoreCase) &&
            path.Contains("/results/", StringComparison.OrdinalIgnoreCase))
        {
            return "jobResult";
        }

        if (path.Contains("/jobs/", StringComparison.OrdinalIgnoreCase) &&
            path.Contains("/cancel", StringComparison.OrdinalIgnoreCase))
        {
            return "cancelJob";
        }

        if (path.Contains("/jobs/", StringComparison.OrdinalIgnoreCase))
        {
            return "jobStatus";
        }

        if (path.Contains("/submitJob", StringComparison.OrdinalIgnoreCase))
        {
            return "submitJob";
        }

        var gpServerIndex = path.IndexOf("/GPServer", StringComparison.OrdinalIgnoreCase);
        if (gpServerIndex >= 0)
        {
            var suffix = path[(gpServerIndex + "/GPServer".Length)..];
            if (suffix.Contains("/FindRoutes/execute", StringComparison.OrdinalIgnoreCase))
            {
                return "solveRoute";
            }

            if (suffix.Contains("/GenerateServiceAreas/execute", StringComparison.OrdinalIgnoreCase))
            {
                return "solveServiceArea";
            }

            if (suffix.Contains("/execute", StringComparison.OrdinalIgnoreCase))
            {
                // The generic GPServer adapter only publishes async built-in tasks,
                // so /execute is not a live operation outside PrintingTools and routing web tools.
                return "unknown";
            }

            if (!string.IsNullOrWhiteSpace(suffix) && suffix != "/")
            {
                return "taskInfo";
            }

            // SOAP GPServer dispatches Execute/SubmitJob via POST /services/{serviceId}/GPServer.
            if (HttpMethods.IsPost(context.Request.Method) &&
                path.StartsWith("/services/", StringComparison.OrdinalIgnoreCase))
            {
                return "execute";
            }
        }

        return "serviceInfo";
    }

    private const string EventStreamContentType = "text/event-stream";

    internal static string? ResolveServingProtocol(PathString path)
    {
        var protocol = ResolveProtocol(path);
        return protocol is not null &&
               Array.IndexOf(HonuaTelemetry.Protocols.NonServingPlane, protocol) < 0
            ? protocol
            : null;
    }

    internal static bool IsLongLivedConnection(HttpContext context)
        => context.WebSockets.IsWebSocketRequest
            || context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols
            || (context.Response.ContentType?.StartsWith(EventStreamContentType, StringComparison.OrdinalIgnoreCase) ?? false)
            || context.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>()?.Method.Type is MethodType.ServerStreaming
                or MethodType.ClientStreaming or MethodType.DuplexStreaming;

    internal static int ResolveServingStatusCode(HttpContext context, string protocol)
    {
        var statusCode = ServedOutcome.ResolveStatusCode(context);
        if (statusCode != StatusCodes.Status200OK)
        {
            return statusCode;
        }

        if (string.Equals(protocol, HonuaTelemetry.Protocols.Grpc, StringComparison.Ordinal))
        {
            if (TryResolveGrpcStatus(context, out var grpcStatus))
            {
                return MapGrpcStatusToHttp(grpcStatus);
            }

            return context.RequestAborted.IsCancellationRequested
                ? ClientClosedRequestStatusCode
                : StatusCodes.Status500InternalServerError;
        }

        return !context.Response.HasStarted && context.RequestAborted.IsCancellationRequested
            ? ClientClosedRequestStatusCode
            : statusCode;
    }

    // Record the gRPC status inside the gRPC-Web middleware, where the trailers are still attached.
    internal static void CaptureGrpcStatus(HttpContext context)
    {
        if (!string.Equals(ResolveProtocol(context.Request.Path), HonuaTelemetry.Protocols.Grpc, StringComparison.Ordinal))
        {
            return;
        }

        if (TryReadGrpcStatus(context, out var grpcStatus))
        {
            context.Items[GrpcStatusItemKey] = grpcStatus;
        }
    }

    private static bool TryResolveGrpcStatus(HttpContext context, out StatusCode grpcStatus)
    {
        if (context.Items.TryGetValue(GrpcStatusItemKey, out var captured) && captured is StatusCode capturedStatus)
        {
            grpcStatus = capturedStatus;
            return true;
        }

        return TryReadGrpcStatus(context, out grpcStatus);
    }

    // Trailers-only responses (a failure before any message) carry grpc-status in the headers;
    // otherwise it is a trailer.
    private static bool TryReadGrpcStatus(HttpContext context, out StatusCode grpcStatus)
    {
        var raw = context.Response.Headers[GrpcStatusHeader].ToString();
        if (string.IsNullOrEmpty(raw))
        {
            raw = context.Features.Get<IHttpResponseTrailersFeature>()?.Trailers[GrpcStatusHeader].ToString();
        }

        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            grpcStatus = (StatusCode)value;
            return true;
        }

        grpcStatus = StatusCode.Unknown;
        return false;
    }

    // Canonical gRPC -> HTTP mapping (google.rpc.Code / grpc-gateway), so status_class and the
    // ops-health error rate read the same for gRPC as for every HTTP protocol.
    private static int MapGrpcStatusToHttp(StatusCode grpcStatus) => grpcStatus switch
    {
        StatusCode.OK => StatusCodes.Status200OK,
        StatusCode.Cancelled => ClientClosedRequestStatusCode,
        StatusCode.InvalidArgument => StatusCodes.Status400BadRequest,
        StatusCode.FailedPrecondition => StatusCodes.Status400BadRequest,
        StatusCode.OutOfRange => StatusCodes.Status400BadRequest,
        StatusCode.Unauthenticated => StatusCodes.Status401Unauthorized,
        StatusCode.PermissionDenied => StatusCodes.Status403Forbidden,
        StatusCode.NotFound => StatusCodes.Status404NotFound,
        StatusCode.AlreadyExists => StatusCodes.Status409Conflict,
        StatusCode.Aborted => StatusCodes.Status409Conflict,
        StatusCode.ResourceExhausted => StatusCodes.Status429TooManyRequests,
        StatusCode.Unimplemented => StatusCodes.Status501NotImplemented,
        StatusCode.Unavailable => StatusCodes.Status503ServiceUnavailable,
        StatusCode.DeadlineExceeded => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status500InternalServerError,
    };

    // The operation is the routed method's full name, which is a member of the finite set of
    // registered RPCs. An unmatched path (unknown service or method) gets "unknown" so a caller
    // cannot mint label values.
    private static string ResolveGrpcOperation(HttpContext context)
    {
        var fullName = context.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>()?.Method.FullName;
        return string.IsNullOrEmpty(fullName) ? UnknownOperation : fullName.TrimStart('/');
    }

    private static string ResolveMcpOperation(string method)
    {
        if (HttpMethods.IsGet(method))
        {
            return "mcp.stream";
        }

        return HttpMethods.IsDelete(method) ? "mcp.session.delete" : "mcp.rpc";
    }

    private static bool StartsWithPathSegment(string path, string prefix)
    {
        return string.Equals(path, prefix, StringComparison.OrdinalIgnoreCase) ||
               (path.Length > prefix.Length &&
                path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                path[prefix.Length] == '/');
    }

    private static bool ContainsPathSegment(string path, string segment)
    {
        var index = path.IndexOf(segment, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return false;
        }

        var end = index + segment.Length;
        return end == path.Length || path[end] == '/';
    }

    private static string ResolvePrintingToolsOperation(string path)
    {
        if (path.Contains("/Get Layout Templates Info Task/execute", StringComparison.OrdinalIgnoreCase))
        {
            return "getLayoutTemplatesInfo";
        }

        if (path.Contains("/jobs/", StringComparison.OrdinalIgnoreCase) &&
            path.Contains("/results/", StringComparison.OrdinalIgnoreCase))
        {
            return "jobResult";
        }

        if (path.Contains("/jobs/", StringComparison.OrdinalIgnoreCase))
        {
            return "jobStatus";
        }

        if (path.Contains("/submitJob", StringComparison.OrdinalIgnoreCase))
        {
            return "submitJob";
        }

        if (path.Contains("/execute", StringComparison.OrdinalIgnoreCase))
        {
            return "execute";
        }

        return "serviceInfo";
    }

    private static string ResolveMapServerOgcOperation(HttpContext context, string prefix)
    {
        var request = context.Request.Query["REQUEST"].ToString();
        if (string.IsNullOrWhiteSpace(request))
        {
            return prefix;
        }

        return ResolveBoundedOgcOperation(prefix, request);
    }

    private static string ResolveStacOperation(string path, string method)
    {
        if (string.Equals(path, "/stac", StringComparison.OrdinalIgnoreCase))
        {
            return "catalog";
        }

        if (string.Equals(path, "/stac/collections", StringComparison.OrdinalIgnoreCase))
        {
            return "collections";
        }

        if (string.Equals(path, "/stac/search", StringComparison.OrdinalIgnoreCase))
        {
            return method.Equals(HttpMethods.Post, StringComparison.OrdinalIgnoreCase)
                ? "search.post"
                : "search.get";
        }

        if (path.StartsWith("/stac/collections/", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("/items/", StringComparison.OrdinalIgnoreCase))
            {
                return "item";
            }

            if (path.EndsWith("/items", StringComparison.OrdinalIgnoreCase))
            {
                return "items";
            }

            return "collection";
        }

        return "stac";
    }

    internal static string ResolveWpsOperation(string? operation) => operation?.Trim().ToUpperInvariant() switch
    {
        null or "" => "wps",
        "GETCAPABILITIES" => "wps.getcapabilities",
        "DESCRIBEPROCESS" => "wps.describeprocess",
        "EXECUTE" => "wps.execute",
        "GETSTATUS" => "wps.getstatus",
        "GETRESULT" => "wps.getresult",
        _ => "wps.unsupported"
    };

    private static string ResolveQueryRequestOperation(HttpContext context, string prefix)
    {
        var request = GetQueryOption(context, "request");
        if (string.IsNullOrWhiteSpace(request))
        {
            return prefix;
        }

        return ResolveBoundedOgcOperation(prefix, request);
    }

    internal static string ResolveBoundedOgcOperation(string prefix, string request)
    {
        var operation = request.Trim().ToUpperInvariant();
        var supported = prefix switch
        {
            "wfs" => operation is "GETCAPABILITIES" or "DESCRIBEFEATURETYPE" or "GETFEATURE" or "GETPROPERTYVALUE" or "TRANSACTION" or "LOCKFEATURE" or "LISTSTOREDQUERIES" or "DESCRIBESTOREDQUERIES" or "CREATESTOREDQUERY" or "DROPSTOREDQUERY",
            "wms" => operation is "GETCAPABILITIES" or "GETMAP" or "GETFEATUREINFO" or "GETLEGENDGRAPHIC",
            "wmts" => operation is "GETCAPABILITIES" or "GETTILE" or "GETFEATUREINFO",
            "wcs" => operation is "GETCAPABILITIES" or "DESCRIBECOVERAGE" or "GETCOVERAGE",
            _ => false
        };
        return supported ? prefix + "." + operation.ToLowerInvariant() : prefix + ".unsupported";
    }

    private static bool HasQueryOption(HttpContext context, string key)
        => GetQueryOption(context, key) is { Length: > 0 };

    private static string GetQueryOption(HttpContext context, string key)
    {
        if (context.Request.Query.TryGetValue(key, out var value))
        {
            return value.ToString();
        }

        if (key.Length > 1 &&
            key[0] == '$' &&
            context.Request.Query.TryGetValue(key[1..], out value))
        {
            return value.ToString();
        }

        return string.Empty;
    }

    private static string ResolveOgcProcessesOperation(string path, string method)
    {
        if (string.Equals(path, "/ogc/processes", StringComparison.OrdinalIgnoreCase))
        {
            return "landing";
        }

        if (path.Contains("/execution", StringComparison.OrdinalIgnoreCase))
        {
            return "execute";
        }

        if (path.Contains("/jobs/", StringComparison.OrdinalIgnoreCase) &&
            path.Contains("/results", StringComparison.OrdinalIgnoreCase))
        {
            return "jobResults";
        }

        if (path.Contains("/jobs/", StringComparison.OrdinalIgnoreCase))
        {
            return method.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ? "dismiss" : "jobStatus";
        }

        if (path.EndsWith("/jobs", StringComparison.OrdinalIgnoreCase))
        {
            return "jobs";
        }

        if (path.EndsWith("/processes/processes", StringComparison.OrdinalIgnoreCase))
        {
            return "processes";
        }

        if (path.Contains("/processes/", StringComparison.OrdinalIgnoreCase))
        {
            return "process";
        }

        if (path.EndsWith("/conformance", StringComparison.OrdinalIgnoreCase))
        {
            return "conformance";
        }

        return "landing";
    }

    private static string? ResolveOgcCommonMetadataOperation(string trimmed, string rootPath)
    {
        if (string.Equals(trimmed, rootPath, StringComparison.OrdinalIgnoreCase))
        {
            return "landing";
        }

        if (trimmed.EndsWith("/conformance", StringComparison.OrdinalIgnoreCase))
        {
            return "conformance";
        }

        if (trimmed.EndsWith("/api", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/openapi.json", StringComparison.OrdinalIgnoreCase))
        {
            return "api";
        }

        return trimmed.EndsWith("/collections", StringComparison.OrdinalIgnoreCase)
            ? "collections"
            : null;
    }

    private static string ResolveOgcFeaturesOperation(string path, string method)
    {
        var trimmed = path.TrimEnd('/');
        if (ResolveOgcCommonMetadataOperation(trimmed, "/ogc/features") is { } commonOperation)
        {
            return commonOperation;
        }

        if (string.Equals(trimmed, "/ogc/features/query", StringComparison.OrdinalIgnoreCase))
        {
            return "items";
        }

        if (trimmed.Contains("/queryables", StringComparison.OrdinalIgnoreCase))
        {
            return "queryables";
        }

        if (trimmed.Contains("/items/batch", StringComparison.OrdinalIgnoreCase))
        {
            return "batch";
        }

        if (ResolveOgcFeaturesAnalyticsOperation(trimmed) is { } analyticsOperation)
        {
            return analyticsOperation;
        }

        if (trimmed.Contains("/items/", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveFeatureMethodOperation(method, "feature");
        }

        return trimmed.Contains("/items", StringComparison.OrdinalIgnoreCase)
            ? ResolveFeatureMethodOperation(method, "query")
            : "collection";
    }

    private static string ResolveFeatureMethodOperation(string method, string readOperation)
        => method.ToUpperInvariant() switch
        {
            "POST" => "create",
            "PUT" or "PATCH" => "update",
            "DELETE" => "delete",
            _ => readOperation
        };

    private static string ResolveOgcRecordsOperation(string path)
    {
        var trimmed = path.TrimEnd('/');
        if (ResolveOgcCommonMetadataOperation(trimmed, "/ogc/records") is { } commonOperation)
        {
            return commonOperation;
        }

        if (trimmed.Contains("/items/", StringComparison.OrdinalIgnoreCase))
        {
            return "item";
        }

        if (trimmed.EndsWith("/items", StringComparison.OrdinalIgnoreCase))
        {
            return "items";
        }

        return trimmed.Contains("/collections/", StringComparison.OrdinalIgnoreCase)
            ? "collection"
            : "records";
    }

    private static string ResolveOgcGeoVolumesOperation(string path)
    {
        var trimmed = path.TrimEnd('/');
        if (ResolveOgcCommonMetadataOperation(trimmed, "/ogc/geovolumes") is { } commonOperation)
        {
            return commonOperation;
        }

        return trimmed.Contains("/collections/", StringComparison.OrdinalIgnoreCase)
            ? "collection"
            : "geovolumes";
    }

    private static string ResolveSensorThingsOperation(string path, string method)
    {
        var remaining = path.Length > 4 ? path[4..].Trim('/') : string.Empty;
        var segmentCount = remaining.Length == 0
            ? 0
            : remaining.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
        if (segmentCount < 2)
        {
            return "service_document";
        }

        return ResolveFeatureMethodOperation(method, "query");
    }

    private static string ResolveOgcEdrOperation(string path)
    {
        var trimmed = path.TrimEnd('/');
        if (ResolveOgcCommonMetadataOperation(trimmed, "/edr") is { } commonOperation)
        {
            return commonOperation;
        }

        if (trimmed.EndsWith("/position", StringComparison.OrdinalIgnoreCase))
        {
            return "position";
        }

        if (trimmed.EndsWith("/cube", StringComparison.OrdinalIgnoreCase))
        {
            return "cube";
        }

        return trimmed.Contains("/collections/", StringComparison.OrdinalIgnoreCase)
            ? "collection"
            : "edr";
    }

    private static string ResolveGeocodeServerOperation(string path)
    {
        var trimmed = path.TrimEnd('/');
        if (trimmed.EndsWith("/findAddressCandidates", StringComparison.OrdinalIgnoreCase))
        {
            return "findAddressCandidates";
        }

        if (trimmed.EndsWith("/reverseGeocode", StringComparison.OrdinalIgnoreCase))
        {
            return "reverseGeocode";
        }

        if (trimmed.EndsWith("/suggest", StringComparison.OrdinalIgnoreCase))
        {
            return "suggest";
        }

        if (trimmed.EndsWith("/geocodeAddresses", StringComparison.OrdinalIgnoreCase))
        {
            return "geocodeAddresses";
        }

        return "metadata";
    }
}
