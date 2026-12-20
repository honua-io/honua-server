// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.LayerUsage;

internal sealed record LayerUsageTarget(
    string Protocol,
    string Operation,
    string? Service,
    IReadOnlyList<string> LayerIds,
    string? Bbox);

internal static class LayerUsageRequestExtractor
{
    public static LayerUsageTarget? TryExtract(HttpRequest request)
    {
        var path = request.Path.Value ?? string.Empty;
        if (TryExtractOgcClassic(request, path) is { } ogcClassic)
        {
            return ogcClassic;
        }

        if (TryExtractOgcApi(request, path) is { } ogcApi)
        {
            return ogcApi;
        }

        return TryExtractGeoServices(request, path);
    }

    private static LayerUsageTarget? TryExtractOgcClassic(HttpRequest request, string path)
    {
        var query = request.Query;
        var service = FirstNonEmpty(query, "SERVICE", "service");
        var operation = FirstNonEmpty(query, "REQUEST", "request");
        if (string.IsNullOrEmpty(service))
        {
            service = InferClassicService(path);
        }

        if (service is null || operation is null)
        {
            return null;
        }

        var protocol = service.ToLowerInvariant();
        if (protocol is not ("wms" or "wfs" or "wcs" or "wmts"))
        {
            return null;
        }

        var layers = ExtractClassicLayerIds(query);
        if (layers.Length == 0)
        {
            return null;
        }

        return new LayerUsageTarget(
            protocol,
            operation,
            null,
            layers,
            FirstNonEmpty(query, "BBOX", "bbox"));
    }

    private static string? InferClassicService(string path)
    {
        if (path.Contains("/wms", StringComparison.OrdinalIgnoreCase))
        {
            return "wms";
        }

        if (path.Contains("/wfs", StringComparison.OrdinalIgnoreCase))
        {
            return "wfs";
        }

        return null;
    }

    private static string[] ExtractClassicLayerIds(IQueryCollection query)
    {
        var raw = FirstNonEmpty(query, "LAYERS", "layers", "TYPENAMES", "typenames", "TYPENAME", "typename", "LAYER", "layer");
        if (!string.IsNullOrEmpty(raw))
        {
            return SplitDistinct(raw);
        }

        var resourceIds = FirstNonEmpty(query, "RESOURCEID", "resourceid");
        if (string.IsNullOrEmpty(resourceIds))
        {
            return [];
        }

        return SplitDistinct(resourceIds)
            .Select(static id =>
            {
                var dot = id.LastIndexOf('.');
                return dot > 0 ? id[..dot] : id;
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static LayerUsageTarget? TryExtractOgcApi(HttpRequest request, string path)
    {
        const string marker = "/collections/";
        var index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var remainder = path[(index + marker.Length)..];
        var slash = remainder.IndexOf('/');
        var collectionId = slash >= 0 ? remainder[..slash] : remainder;
        if (string.IsNullOrWhiteSpace(collectionId))
        {
            return null;
        }

        return new LayerUsageTarget(
            "ogc-api",
            request.Method,
            null,
            [collectionId],
            FirstNonEmpty(request.Query, "bbox", "BBOX"));
    }

    private static LayerUsageTarget? TryExtractGeoServices(HttpRequest request, string path)
    {
        const string marker = "/services/";
        var index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var segments = path[(index + marker.Length)..]
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length < 3)
        {
            return null;
        }

        var serverTypeIndex = Array.FindIndex(segments, static s =>
            string.Equals(s, "FeatureServer", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s, "MapServer", StringComparison.OrdinalIgnoreCase));
        if (serverTypeIndex < 1 || serverTypeIndex + 1 >= segments.Length)
        {
            return null;
        }

        var serviceName = string.Join('/', segments[..serverTypeIndex]);
        var layerId = segments[serverTypeIndex + 1];
        var operation = serverTypeIndex + 2 < segments.Length ? segments[serverTypeIndex + 2] : request.Method;
        return new LayerUsageTarget(
            "geoservices",
            operation,
            serviceName,
            [layerId],
            FirstNonEmpty(request.Query, "geometry", "bbox"));
    }

    private static string? FirstNonEmpty(IQueryCollection query, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (query.TryGetValue(key, out var values) && !string.IsNullOrWhiteSpace(values.ToString()))
            {
                return values.ToString().Trim();
            }
        }

        return null;
    }

    private static string[] SplitDistinct(string raw) =>
        raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
