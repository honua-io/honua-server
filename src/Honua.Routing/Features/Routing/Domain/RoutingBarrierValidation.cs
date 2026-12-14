// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Routing.Features.Routing.Domain;

public static class RoutingBarrierValidation
{
    public const int DefaultMaxVerticesPerBarrier = 50_000;

    public const int DefaultMaxTotalBarrierVertices = 100_000;

    public const int DefaultMaxPartsPerBarrier = 1_000;

    public static string? ValidateComplexity(
        IReadOnlyList<RouteBarrier> barriers,
        int maxVerticesPerBarrier = DefaultMaxVerticesPerBarrier,
        int maxTotalBarrierVertices = DefaultMaxTotalBarrierVertices,
        int maxPartsPerBarrier = DefaultMaxPartsPerBarrier)
    {
        ArgumentNullException.ThrowIfNull(barriers);
        if (barriers.Count == 0)
        {
            return null;
        }

        var effectivePerBarrier = maxVerticesPerBarrier > 0 ? maxVerticesPerBarrier : DefaultMaxVerticesPerBarrier;
        var effectiveTotal = maxTotalBarrierVertices > 0 ? maxTotalBarrierVertices : DefaultMaxTotalBarrierVertices;
        var effectiveParts = maxPartsPerBarrier > 0 ? maxPartsPerBarrier : DefaultMaxPartsPerBarrier;

        var totalVertices = 0;
        for (var i = 0; i < barriers.Count; i++)
        {
            var barrier = barriers[i];
            if (string.IsNullOrWhiteSpace(barrier.GeometryGeoJson))
            {
                return $"Barrier #{i + 1} geometry is empty.";
            }

            try
            {
                using var document = JsonDocument.Parse(barrier.GeometryGeoJson);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var typeProp)
                    || typeProp.ValueKind != JsonValueKind.String
                    || !root.TryGetProperty("coordinates", out var coordinates)
                    || coordinates.ValueKind != JsonValueKind.Array)
                {
                    return $"Barrier #{i + 1} geometry must be a valid GeoJSON geometry object.";
                }

                var geometryType = typeProp.GetString();
                var barrierVertices = 0;
                var barrierParts = 0;
                var error = CountCoordinates(
                    geometryType,
                    coordinates,
                    effectivePerBarrier,
                    effectiveParts,
                    ref barrierVertices,
                    ref barrierParts);
                if (error is not null)
                {
                    return $"Barrier #{i + 1} {error}";
                }

                totalVertices += barrierVertices;
                if (totalVertices > effectiveTotal)
                {
                    return $"Total barrier vertex count exceeds the maximum of {effectiveTotal}.";
                }
            }
            catch (JsonException)
            {
                return $"Barrier #{i + 1} geometry is not valid GeoJSON.";
            }
        }

        return null;
    }

    private static string? CountCoordinates(
        string? geometryType,
        JsonElement coordinates,
        int maxVerticesPerBarrier,
        int maxPartsPerBarrier,
        ref int vertices,
        ref int parts)
    {
        return geometryType switch
        {
            "Point" => CountPosition(coordinates, maxVerticesPerBarrier, ref vertices),
            "MultiPoint" or "LineString" => CountPositionList(coordinates, maxVerticesPerBarrier, ref vertices),
            "MultiLineString" or "Polygon" => CountPartList(coordinates, maxVerticesPerBarrier, maxPartsPerBarrier, ref vertices, ref parts),
            "MultiPolygon" => CountMultiPolygon(coordinates, maxVerticesPerBarrier, maxPartsPerBarrier, ref vertices, ref parts),
            _ => $"has unsupported geometry type '{geometryType}'.",
        };
    }

    private static string? CountMultiPolygon(
        JsonElement polygons,
        int maxVerticesPerBarrier,
        int maxPartsPerBarrier,
        ref int vertices,
        ref int parts)
    {
        foreach (var polygon in polygons.EnumerateArray())
        {
            if (polygon.ValueKind != JsonValueKind.Array)
            {
                return "contains a malformed polygon part.";
            }

            var error = CountPartList(polygon, maxVerticesPerBarrier, maxPartsPerBarrier, ref vertices, ref parts);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    private static string? CountPartList(
        JsonElement partList,
        int maxVerticesPerBarrier,
        int maxPartsPerBarrier,
        ref int vertices,
        ref int parts)
    {
        foreach (var part in partList.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Array)
            {
                return "contains a malformed coordinate ring or path.";
            }

            parts++;
            if (parts > maxPartsPerBarrier)
            {
                return $"part/ring count exceeds the maximum of {maxPartsPerBarrier}.";
            }

            var error = CountPositionList(part, maxVerticesPerBarrier, ref vertices);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    private static string? CountPositionList(
        JsonElement positions,
        int maxVerticesPerBarrier,
        ref int vertices)
    {
        foreach (var position in positions.EnumerateArray())
        {
            var error = CountPosition(position, maxVerticesPerBarrier, ref vertices);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    private static string? CountPosition(
        JsonElement position,
        int maxVerticesPerBarrier,
        ref int vertices)
    {
        if (position.ValueKind != JsonValueKind.Array)
        {
            return "contains a malformed coordinate vertex.";
        }

        var ordinateCount = 0;
        foreach (var ordinate in position.EnumerateArray())
        {
            if (ordinate.ValueKind != JsonValueKind.Number
                || !ordinate.TryGetDouble(out var value)
                || !double.IsFinite(value))
            {
                return "contains a non-finite or non-numeric coordinate.";
            }

            ordinateCount++;
            if (ordinateCount >= 2)
            {
                break;
            }
        }

        if (ordinateCount < 2)
        {
            return "contains a coordinate with fewer than two ordinates.";
        }

        vertices++;
        return vertices > maxVerticesPerBarrier
            ? $"vertex count exceeds the maximum of {maxVerticesPerBarrier}."
            : null;
    }
}
