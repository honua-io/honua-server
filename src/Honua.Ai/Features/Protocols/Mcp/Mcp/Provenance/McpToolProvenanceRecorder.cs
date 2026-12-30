// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Ai.Protocols.Mcp.Provenance;

internal sealed record QueryProvenanceContext
{
    public required MetadataV2GraphSnapshot Snapshot { get; init; }

    public required MapToolLayerContext Layer { get; init; }

    public required McpQueryFeaturesArgument Argument { get; init; }

    public required int Limit { get; init; }

    public required int Offset { get; init; }

    public required int OutSrid { get; init; }

    public required bool ReturnGeometry { get; init; }

    public required bool ReturnCountOnly { get; init; }
}

internal sealed record DescribeProvenanceContext
{
    public required MetadataV2GraphSnapshot Snapshot { get; init; }

    public required MapToolLayerContext Layer { get; init; }

    public required int ServiceLayerIndex { get; init; }

    public required bool IncludeRowCount { get; init; }
}

internal sealed record RenderProvenanceContext
{
    public required MetadataV2GraphSnapshot Snapshot { get; init; }

    public required IReadOnlyList<McpRenderedLayer> RenderedLayers { get; init; }

    public required double[] Bbox { get; init; }

    public required int BboxSrid { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public required bool Transparent { get; init; }
}

internal static class McpToolProvenanceRecorder
{
    public static void RecordQueryFeatures(
        HttpContext httpContext,
        QueryProvenanceContext context,
        McpToolsCallResult result)
    {
        var scope = McpProvenanceScope.TryGet(httpContext);
        if (scope is null || result.StructuredContent is not { } payload)
        {
            return;
        }

        var layerIndex = context.Argument.ServiceLayerIndex ?? context.Layer.Publication.LayerIndex ?? 0;
        scope.RecordLayer(BuildLayerReference(context.Snapshot, context.Layer, layerIndex));

        var servicePath = SanitizeServicePath(context.Snapshot.Graph, context.Layer.Service);
        var queryParams = BuildQueryParams(context);
        scope.RecordRequest(new McpReplayableRequestInput
        {
            Protocol = "geoservices-rest",
            Method = "GET",
            Path = $"{servicePath}/FeatureServer/{layerIndex.ToString(CultureInfo.InvariantCulture)}/query",
            QueryParameters = queryParams,
            ResponseSha256 = McpCanonicalDigest.Compute(payload),
        });
    }

    public static void RecordDescribeLayer(
        HttpContext httpContext,
        DescribeProvenanceContext context,
        McpToolsCallResult result)
    {
        var scope = McpProvenanceScope.TryGet(httpContext);
        if (scope is null || result.StructuredContent is not { } payload)
        {
            return;
        }

        scope.RecordLayer(BuildLayerReference(context.Snapshot, context.Layer, context.ServiceLayerIndex));

        var servicePath = SanitizeServicePath(context.Snapshot.Graph, context.Layer.Service);
        var layerSegment = context.ServiceLayerIndex.ToString(CultureInfo.InvariantCulture);
        var payloadDigest = McpCanonicalDigest.Compute(payload);
        scope.RecordRequest(new McpReplayableRequestInput
        {
            Protocol = "geoservices-rest",
            Method = "GET",
            Path = $"{servicePath}/FeatureServer/{layerSegment}",
            QueryParameters = [new KeyValuePair<string, string?>("f", "json")],
            ResponseSha256 = payloadDigest,
        });

        if (context.IncludeRowCount)
        {
            scope.RecordRequest(BuildDescribeCountRequest(servicePath, layerSegment, payloadDigest));
        }
    }

    private static McpReplayableRequestInput BuildDescribeCountRequest(
        string servicePath,
        string layerSegment,
        string payloadDigest)
    {
        return new McpReplayableRequestInput
        {
            Protocol = "geoservices-rest",
            Method = "GET",
            Path = $"{servicePath}/FeatureServer/{layerSegment}/query",
            QueryParameters =
            [
                new KeyValuePair<string, string?>("f", "json"),
                new KeyValuePair<string, string?>("returnCountOnly", "true"),
                new KeyValuePair<string, string?>("where", "1=1"),
            ],
            ResponseSha256 = payloadDigest,
        };
    }

    public static void RecordRenderMap(
        HttpContext httpContext,
        RenderProvenanceContext context,
        ReadOnlySpan<byte> imageBytes)
    {
        var scope = McpProvenanceScope.TryGet(httpContext);
        if (scope is null || context.RenderedLayers.Count == 0)
        {
            return;
        }

        RecordRenderLayers(scope, context);
        var imageDigest = McpCanonicalDigest.ComputeBytes(imageBytes);
        var layersByService = context.RenderedLayers
            .GroupBy(static layer => layer.ServiceId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var serviceLayers in layersByService)
        {
            scope.RecordRequest(new McpReplayableRequestInput
            {
                Protocol = "geoservices-rest",
                Method = "GET",
                Path = $"{ResolveRenderServicePath(context.Snapshot.Graph, serviceLayers.Key)}/MapServer/export",
                QueryParameters = BuildRenderQueryParams(context, serviceLayers),
                ResponseSha256 = imageDigest,
                IsPartialResponse = layersByService.Length > 1,
            });
        }
    }

    private static string ResolveRenderServicePath(MetadataV2Graph graph, string serviceId)
    {
        var service = graph.Services.FirstOrDefault(candidate =>
            string.Equals(candidate.Metadata.Id, serviceId, StringComparison.OrdinalIgnoreCase));
        return service is not null
            ? SanitizeServicePath(graph, service)
            : "/rest/services/" + AgentNoteUntrustedTextSanitizer.SanitizeUriPathSegment(serviceId, 128);
    }

    private static void RecordRenderLayers(McpProvenanceScope scope, RenderProvenanceContext context)
    {
        var version = FormatSnapshotVersion(context.Snapshot);
        foreach (var layer in context.RenderedLayers)
        {
            var layerId = AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(
                $"{layer.ServiceId}/{layer.ServiceLayerIndex.ToString(CultureInfo.InvariantCulture)}",
                256);
            scope.RecordLayer(new McpProvenanceLayerReference
            {
                LayerId = layerId,
                Version = version,
                ResourceUri = McpResourceUris.LayerAgentNoteUri(layerId),
                SourceRevision = context.Snapshot.Revision.ToString(CultureInfo.InvariantCulture),
            });
        }
    }

    private static List<KeyValuePair<string, string?>> BuildRenderQueryParams(
        RenderProvenanceContext context,
        IEnumerable<McpRenderedLayer> serviceLayers) =>
    [
        new("bbox", string.Join(',', context.Bbox.Select(static v => v.ToString("R", CultureInfo.InvariantCulture)))),
        new("bboxSR", context.BboxSrid.ToString(CultureInfo.InvariantCulture)),
        new("f", "image"),
        new("format", "png"),
        new("imageSR", context.BboxSrid.ToString(CultureInfo.InvariantCulture)),
        new("layers", "show:" + string.Join(',', serviceLayers.Select(static layer =>
            layer.ServiceLayerIndex.ToString(CultureInfo.InvariantCulture)))),
        new("size", string.Create(CultureInfo.InvariantCulture, $"{context.Width},{context.Height}")),
        new("transparent", context.Transparent ? "true" : "false"),
    ];

    public static void RecordJobResults(
        HttpContext httpContext,
        AnalysisResultPackage package,
        McpJobResultsResource output)
    {
        var scope = McpProvenanceScope.TryGet(httpContext);
        if (scope is null)
        {
            return;
        }

        RecordJobLayers(scope, package, output.JobId);
        var gpArtifacts = BuildGeoprocessingArtifacts(output);
        var normalizedStatus = NormalizeJobStatus(package.Status);
        var legacyUri = IsValidResultPackageId(package.ResultPackageId)
            ? $"honua://results/{package.ResultPackageId}/provenance"
            : null;

        scope.RecordGeoprocessing(
            new McpGeoprocessingProvenance
            {
                JobId = AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(output.JobId, 128).Replace('/', '_').Replace(':', '_'),
                Status = normalizedStatus,
                Artifacts = gpArtifacts,
            },
            legacyUri);

        var serialized = McpToolHelpers.SerializeStructured(output, McpJsonContext.Default.McpJobResultsResource).element;
        var safeJobSegment = AgentNoteUntrustedTextSanitizer.SanitizeUriPathSegment(output.JobId, 128);
        scope.RecordRequest(new McpReplayableRequestInput
        {
            Protocol = "ogc-api-processes",
            Method = "GET",
            Path = $"/ogc/processes/jobs/{safeJobSegment}/results",
            QueryParameters = [new KeyValuePair<string, string?>("f", "json")],
            ResponseSha256 = McpCanonicalDigest.Compute(serialized),
        });
    }

    private static McpProvenanceLayerReference BuildLayerReference(
        MetadataV2GraphSnapshot snapshot,
        MapToolLayerContext layer,
        int layerIndex)
    {
        var rawId = !string.IsNullOrWhiteSpace(layer.Publication.Metadata.Id)
            ? layer.Publication.Metadata.Id
            : $"{layer.Service.Metadata.Id}/{layerIndex.ToString(CultureInfo.InvariantCulture)}";
        var layerId = AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(rawId, 256);
        return new McpProvenanceLayerReference
        {
            LayerId = layerId,
            Version = FormatSnapshotVersion(snapshot),
            ResourceUri = McpResourceUris.LayerAgentNoteUri(layerId),
            SourceRevision = snapshot.Revision.ToString(CultureInfo.InvariantCulture),
        };
    }

    private static string FormatSnapshotVersion(MetadataV2GraphSnapshot snapshot)
    {
        var etag = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(snapshot.Etag, 96);
        var version = string.Create(CultureInfo.InvariantCulture, $"rev:{snapshot.Revision}:{etag}");
        return version.Length <= 128 ? version : version[..128];
    }

    private static string SanitizeServicePath(MetadataV2Graph graph, MetadataV2Service service)
    {
        var rawPath = MetadataV2ServicePaths.GeoServicesPath(graph, service);
        var cleaned = AgentNoteUntrustedTextSanitizer.SanitizeUriPathSegment(rawPath, 200);
        return "/" + cleaned;
    }

    private static List<KeyValuePair<string, string?>> BuildQueryParams(QueryProvenanceContext context)
    {
        var whereClause = string.IsNullOrWhiteSpace(context.Argument.Where)
            ? "1=1"
            : context.Argument.Where.Trim();
        var parameters = new List<KeyValuePair<string, string?>>
        {
            new("f", context.ReturnCountOnly ? "json" : "geojson"),
            new("outSR", context.OutSrid.ToString(CultureInfo.InvariantCulture)),
            new("resultOffset", context.Offset.ToString(CultureInfo.InvariantCulture)),
            new("resultRecordCount", context.Limit.ToString(CultureInfo.InvariantCulture)),
            new("returnCountOnly", context.ReturnCountOnly ? "true" : "false"),
            new("returnGeometry", context.ReturnGeometry ? "true" : "false"),
            new("where", whereClause),
        };

        if (context.Argument.OutFields is { Count: > 0 } outFields)
        {
            parameters.Add(new("outFields", string.Join(',', outFields)));
        }

        if (context.Argument.Bbox is { Count: 4 } bbox)
        {
            parameters.Add(new("geometry", string.Join(',', bbox.Select(static v => v.ToString("R", CultureInfo.InvariantCulture)))));
            parameters.Add(new("geometryType", "esriGeometryEnvelope"));
            parameters.Add(new("inSR", (context.Argument.BboxSrid ?? 4326).ToString(CultureInfo.InvariantCulture)));
            parameters.Add(new("spatialRel", "esriSpatialRelIntersects"));
        }

        return parameters;
    }

    private static void RecordJobLayers(McpProvenanceScope scope, AnalysisResultPackage package, string jobId)
    {
        var recordedAny = false;
        foreach (var source in package.Provenance.Sources)
        {
            if (string.IsNullOrWhiteSpace(source.SourceId))
            {
                continue;
            }

            var layerId = AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(source.SourceId, 256);
            var version = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(
                string.IsNullOrWhiteSpace(source.Version) ? "unknown" : source.Version,
                128);
            scope.RecordLayer(new McpProvenanceLayerReference
            {
                LayerId = layerId,
                Version = version.Length > 0 ? version : "unknown",
            });
            recordedAny = true;
        }

        if (!recordedAny)
        {
            var fallbackId = AgentNoteUntrustedTextSanitizer.SanitizeIdentifier($"job:{jobId}", 256);
            scope.RecordLayer(new McpProvenanceLayerReference
            {
                LayerId = fallbackId,
                Version = package.Status.ToString().ToLowerInvariant(),
            });
        }
    }

    private static List<McpGeoprocessingArtifactDigest> BuildGeoprocessingArtifacts(McpJobResultsResource output)
    {
        var artifacts = new List<McpGeoprocessingArtifactDigest>(output.Artifacts.Count);
        foreach (var artifact in output.Artifacts)
        {
            if (string.IsNullOrWhiteSpace(artifact.ArtifactId))
            {
                continue;
            }

            var digest = NormalizeArtifactDigest(artifact);

            artifacts.Add(new McpGeoprocessingArtifactDigest
            {
                ArtifactId = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(artifact.ArtifactId, 200),
                Sha256 = digest,
                Bytes = artifact.UriLength,
            });
        }

        return artifacts;
    }

    private static string NormalizeArtifactDigest(McpArtifactRef artifact)
    {
        if (string.IsNullOrWhiteSpace(artifact.ReferenceSha256))
        {
            return McpCanonicalDigest.ComputeText(artifact.ArtifactId);
        }

        var normalized = artifact.ReferenceSha256.Trim().ToLowerInvariant();
        return normalized.StartsWith(McpCanonicalDigest.Prefix, StringComparison.Ordinal)
            ? normalized
            : McpCanonicalDigest.Prefix + normalized;
    }

    private static string? NormalizeJobStatus(GeoprocessingWorkflowStatus status) => status switch
    {
        GeoprocessingWorkflowStatus.Completed => "succeeded",
        GeoprocessingWorkflowStatus.Failed => "failed",
        GeoprocessingWorkflowStatus.Cancelled => "cancelled",
        _ => null,
    };

    private static bool IsValidResultPackageId(string? resultPackageId)
    {
        if (string.IsNullOrWhiteSpace(resultPackageId))
        {
            return false;
        }

        for (var i = 0; i < resultPackageId.Length; i++)
        {
            var ch = resultPackageId[i];
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
