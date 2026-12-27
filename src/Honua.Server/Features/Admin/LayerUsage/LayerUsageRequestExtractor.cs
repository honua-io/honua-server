// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Server.Features.Admin.LayerUsage;

internal sealed record LayerUsageTarget
{
    public required string Protocol { get; init; }
    public required string Operation { get; init; }
    public string? Service { get; init; }
    public required IReadOnlyList<string> LayerIds { get; init; }
    public string? Bbox { get; init; }
}

internal static class LayerUsageRequestExtractor
{
    public static bool CouldServePublishedLayers(string path) =>
        path.Contains("/services/", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/collections/", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/wms", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/wfs", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/wcs", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/wmts", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/ogc/", StringComparison.OrdinalIgnoreCase)
        || path.Contains("/tiles", StringComparison.OrdinalIgnoreCase);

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

        return new LayerUsageTarget
        {
            Protocol = protocol,
            Operation = operation,
            Service = null,
            LayerIds = layers,
            Bbox = FirstNonEmpty(query, "BBOX", "bbox")
        };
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

        if (path.Contains("/wcs", StringComparison.OrdinalIgnoreCase))
        {
            return "wcs";
        }

        return null;
    }

    private static string[] ExtractClassicLayerIds(IQueryCollection query)
    {
        var raw = FirstNonEmpty(
            query,
            "LAYERS",
            "layers",
            "TYPENAMES",
            "typenames",
            "TYPENAME",
            "typename",
            "LAYER",
            "layer",
            "COVERAGEID",
            "coverageid",
            "COVERAGE",
            "coverage");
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

        return new LayerUsageTarget
        {
            Protocol = "ogc-api",
            Operation = request.Method,
            Service = null,
            LayerIds = [collectionId],
            Bbox = FirstNonEmpty(request.Query, "bbox", "BBOX")
        };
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

        return BuildGeoServicesTarget(request, segments, serverTypeIndex);
    }

    private static LayerUsageTarget? BuildGeoServicesTarget(
        HttpRequest request,
        string[] segments,
        int serverTypeIndex)
    {
        var serviceName = string.Join('/', segments[..serverTypeIndex]);
        var remainder = segments[(serverTypeIndex + 1)..];
        var segmentAfterServer = remainder[0];
        var bbox = FirstNonEmpty(request.Query, "geometry", "bbox");
        if (IsLayerIdSegment(segmentAfterServer))
        {
            var layerOperation = remainder.Length > 1 ? remainder[1] : request.Method;
            return new LayerUsageTarget
            {
                Protocol = "geoservices",
                Operation = layerOperation,
                Service = serviceName,
                LayerIds = [segmentAfterServer],
                Bbox = bbox
            };
        }

        var serviceLayerIds = ExtractGeoServicesQueryLayerIds(request.Query);
        return serviceLayerIds.Length == 0
            ? null
            : new LayerUsageTarget
            {
                Protocol = "geoservices",
                Operation = segmentAfterServer,
                Service = serviceName,
                LayerIds = serviceLayerIds,
                Bbox = bbox
            };
    }

    private static bool IsLayerIdSegment(string segment) =>
        int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static string[] ExtractGeoServicesQueryLayerIds(IQueryCollection query)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ids.UnionWith(ParseLayersParamIds(FirstNonEmpty(query, "layers", "LAYERS")));
        ids.UnionWith(ParseLayerDefsIds(FirstNonEmpty(query, "layerDefs", "layerdefs")));
        var singleLayerId = FirstNonEmpty(query, "layerId", "layerid");
        if (singleLayerId is not null && IsLayerIdSegment(singleLayerId))
        {
            ids.Add(singleLayerId);
        }

        return ids.ToArray();
    }

    private static string[] ParseLayersParamIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("hide:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("exclude:", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var body = StripInclusionPrefix(trimmed);
        return SplitDistinct(body)
            .Where(IsLayerIdSegment)
            .ToArray();
    }

    private static string StripInclusionPrefix(string value)
    {
        ReadOnlySpan<string> prefixes = ["show:", "include:", "visible:", "top:", "all:"];
        foreach (var prefix in prefixes)
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return value[prefix.Length..];
            }
        }

        return value;
    }

    private static string[] ParseLayerDefsIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var trimmed = raw.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            return ExtractObjectLayerIdKeys(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    private static string[] ExtractObjectLayerIdKeys(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return root.EnumerateObject()
            .Select(static property => property.Name)
            .Where(IsLayerIdSegment)
            .ToArray();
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
