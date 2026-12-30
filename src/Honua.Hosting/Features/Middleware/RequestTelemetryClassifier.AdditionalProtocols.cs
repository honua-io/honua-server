// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ServiceDefaults;

namespace Honua.Infrastructure.Middleware;

internal static partial class RequestTelemetryClassifier
{
    private const string RoutingRestPathPrefix = "/api/v1/routing";

    private static string? ResolveAdditionalProtocol(string value)
    {
        if (StartsWithPathSegment(value, "/static"))
        {
            return HonuaTelemetry.Protocols.StaticMap;
        }

        if (StartsWithPathSegment(value, "/elevation"))
        {
            return HonuaTelemetry.Protocols.Elevation;
        }

        if (StartsWithPathSegment(value, "/sta"))
        {
            return HonuaTelemetry.Protocols.SensorThings;
        }

        if (StartsWithPathSegment(value, "/edr"))
        {
            return HonuaTelemetry.Protocols.OgcEdr;
        }

        if (StartsWithPathSegment(value, OgcStylesPathPrefix))
        {
            return HonuaTelemetry.Protocols.OgcStyles;
        }

        return IsRoutingRestPath(value)
            ? HonuaTelemetry.Protocols.NAServer
            : ResolveServiceTypeProtocol(value);
    }

    private static string? ResolveAdditionalOperation(string path, string method)
    {
        if (StartsWithPathSegment(path, "/static"))
        {
            return "render";
        }

        if (StartsWithPathSegment(path, "/elevation"))
        {
            return ResolveElevationOperation(path);
        }

        if (StartsWithPathSegment(path, "/sta"))
        {
            return ResolveSensorThingsOperation(path, method);
        }

        return ResolveServiceTypeOperation(path) ?? ResolveAdditionalOgcOperation(path, method);
    }

    private static string? ResolveAdditionalOgcOperation(string path, string method)
    {
        if (StartsWithPathSegment(path, "/edr"))
        {
            return ResolveOgcEdrOperation(path);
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

        if (StartsWithPathSegment(path, OgcStylesPathPrefix))
        {
            return ResolveOgcStylesOperation(path, method);
        }

        return StartsWithPathSegment(path, "/ogc/geovolumes")
            ? ResolveOgcGeoVolumesOperation(path)
            : null;
    }

    private static bool IsRoutingRestPath(string path)
    {
        var trimmed = path.TrimEnd('/');
        return string.Equals(trimmed, RoutingRestPathPrefix, StringComparison.OrdinalIgnoreCase) ||
               trimmed.EndsWith(RoutePathSuffix, StringComparison.OrdinalIgnoreCase) ||
               trimmed.EndsWith(TravelTimeAreasPathSuffix, StringComparison.OrdinalIgnoreCase);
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

    private static string ResolveElevationOperation(string path)
    {
        var trimmed = path.TrimEnd('/');
        if (trimmed.EndsWith("/value", StringComparison.OrdinalIgnoreCase))
        {
            return "elevation.value";
        }

        if (trimmed.EndsWith("/profile", StringComparison.OrdinalIgnoreCase))
        {
            return "elevation.profile";
        }

        if (trimmed.EndsWith("/line-of-sight", StringComparison.OrdinalIgnoreCase))
        {
            return "elevation.line-of-sight";
        }

        if (trimmed.EndsWith("/viewshed", StringComparison.OrdinalIgnoreCase))
        {
            return "elevation.viewshed";
        }

        if (trimmed.EndsWith("/sun-shadow", StringComparison.OrdinalIgnoreCase))
        {
            return "elevation.sun-shadow";
        }

        if (trimmed.EndsWith("/slice", StringComparison.OrdinalIgnoreCase))
        {
            return "elevation.slice";
        }

        return UnknownOperation;
    }

    private static string? ResolveOgcCommonMetadataOperation(string trimmed, string rootPath)
    {
        if (string.Equals(trimmed, rootPath, StringComparison.OrdinalIgnoreCase))
        {
            return "landing";
        }

        if (string.Equals(trimmed, $"{rootPath}/conformance", StringComparison.OrdinalIgnoreCase))
        {
            return "conformance";
        }

        if (string.Equals(trimmed, $"{rootPath}/api", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, $"{rootPath}/openapi.json", StringComparison.OrdinalIgnoreCase))
        {
            return "api";
        }

        return string.Equals(trimmed, $"{rootPath}/collections", StringComparison.OrdinalIgnoreCase)
            ? "collections"
            : null;
    }

    private static string ResolveOgcFeaturesOperation(string path, string method)
    {
        var trimmed = path.TrimEnd('/');
        if (string.Equals(trimmed, "/collections", StringComparison.OrdinalIgnoreCase))
        {
            return "collections";
        }

        if (ResolveOgcCommonMetadataOperation(trimmed, "/ogc/features") is { } commonOperation)
        {
            return commonOperation;
        }

        if (string.Equals(trimmed, "/ogc/features/query", StringComparison.OrdinalIgnoreCase))
        {
            return "items";
        }

        if (trimmed.Contains("/items/batch", StringComparison.OrdinalIgnoreCase))
        {
            return "batch";
        }

        if (trimmed.Contains("/items/", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveFeatureMethodOperation(method, "feature");
        }

        if (trimmed.EndsWith("/items", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveFeatureMethodOperation(method, "query");
        }

        return ResolveOgcFeaturesCollectionOperation(trimmed);
    }

    private static string ResolveOgcFeaturesCollectionOperation(string trimmed)
    {
        if (trimmed.EndsWith("/queryables", StringComparison.OrdinalIgnoreCase))
        {
            return "queryables";
        }

        if (trimmed.EndsWith("/agents", StringComparison.OrdinalIgnoreCase))
        {
            return "agents";
        }

        if (ResolveOgcFeaturesAnalyticsOperation(trimmed) is { } analyticsOperation)
        {
            return analyticsOperation;
        }

        if (trimmed.Contains("/collections/", StringComparison.OrdinalIgnoreCase))
        {
            return "collection";
        }

        return StartsWithPathSegment(trimmed, "/ogc/features/schemas") ? "schema" : UnknownOperation;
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

        if (remaining.EndsWith("/ObservationsStream", StringComparison.OrdinalIgnoreCase))
        {
            return "stream";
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
