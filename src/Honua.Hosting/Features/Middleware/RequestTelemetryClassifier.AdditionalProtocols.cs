// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ServiceDefaults;

namespace Honua.Infrastructure.Middleware;

internal static partial class RequestTelemetryClassifier
{
    private const string OgcEdrProtocol = "OGC-EDR";
    private const string GeocodeServerProtocol = "GeocodeServer";

    private static string? ResolveAdditionalProtocol(string value)
    {
        if (StartsWithPathSegment(value, "/sta"))
        {
            return HonuaTelemetry.Protocols.SensorThings;
        }

        if (StartsWithPathSegment(value, "/edr"))
        {
            return OgcEdrProtocol;
        }

        if (ContainsPathSegment(value, "/GeocodeServer"))
        {
            return GeocodeServerProtocol;
        }

        return IsRoutingRestPath(value) ? HonuaTelemetry.Protocols.NAServer : null;
    }

    private static string? ResolveAdditionalOperation(string path, string method)
    {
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

        if (StartsWithPathSegment(path, "/ogc/features") ||
            StartsWithPathSegment(path, "/collections"))
        {
            return ResolveOgcFeaturesOperation(path, method);
        }

        if (StartsWithPathSegment(path, "/ogc/records"))
        {
            return ResolveOgcRecordsOperation(path);
        }

        return StartsWithPathSegment(path, "/ogc/geovolumes")
            ? ResolveOgcGeoVolumesOperation(path)
            : null;
    }

    private static bool IsRoutingRestPath(string path)
    {
        var trimmed = path.TrimEnd('/');
        return trimmed.EndsWith(RoutePathSuffix, StringComparison.OrdinalIgnoreCase) ||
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
