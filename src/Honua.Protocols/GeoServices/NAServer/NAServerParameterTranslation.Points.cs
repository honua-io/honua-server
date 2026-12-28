// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Routing.Features.Routing.Domain;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.GeoServices.NAServer;

internal static partial class NAServerParameterTranslation
{
    public static IReadOnlyList<DemandPoint> ParseDemandPoints(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var trimmed = value.Trim();
        if (trimmed[0] == '{')
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(trimmed);
            }
            catch (JsonException ex)
            {
                throw new NAServerParameterException($"'demandPoints' is not valid JSON: {ex.Message}");
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("features", out var features) &&
                    features.ValueKind == JsonValueKind.Array)
                {
                    var demand = new List<DemandPoint>();
                    foreach (var feature in features.EnumerateArray())
                    {
                        var point = ReadFeaturePoint(feature)
                            ?? throw MissingPointGeometry("demandPoints", demand.Count);
                        var weight = 1.0;
                        if (feature.TryGetProperty("attributes", out var attrs) &&
                            attrs.ValueKind == JsonValueKind.Object &&
                            TryReadWeight(attrs, out var w))
                        {
                            weight = w;
                        }

                        demand.Add(new DemandPoint(point, weight));
                    }

                    return demand;
                }
            }
        }

        // Fallback: bare points (weight 1 each).
        return ParsePoints(value, "demandPoints").Select(p => new DemandPoint(p, 1.0)).ToList();
    }

    private static bool TryReadWeight(JsonElement attributes, out double weight)
    {
        weight = 1.0;
        foreach (var name in (ReadOnlySpan<string>)["Weight", "weight", "DemandWeight"])
        {
            if (attributes.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.Number)
            {
                if (!value.TryGetDouble(out var parsed) || !double.IsFinite(parsed))
                {
                    throw new NAServerParameterException($"'{name}' must be a finite number.");
                }

                if (parsed < 0)
                {
                    throw new NAServerParameterException($"'{name}' must be non-negative.");
                }

                weight = parsed;
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<RoutePoint> ParsePoints(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var trimmed = value.Trim();
        if (trimmed[0] == '{' || trimmed[0] == '[')
        {
            return ParseJsonPoints(trimmed, parameterName);
        }

        return ParseDelimitedPoints(trimmed, parameterName);
    }

    private static List<RoutePoint> ParseJsonPoints(string json, string parameterName)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new NAServerParameterException(
                $"'{parameterName}' is not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;

            // FeatureSet: { "features": [ { "geometry": { "x", "y" } }, ... ] }
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("features", out var features) &&
                features.ValueKind == JsonValueKind.Array)
            {
                return ReadOnePointPerEntry(features, parameterName, ReadFeaturePoint);
            }

            // Geometry collection: { "geometries": [ { "x", "y" }, ... ] }
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("geometries", out var geometries) &&
                geometries.ValueKind == JsonValueKind.Array)
            {
                return ReadOnePointPerEntry(geometries, parameterName, ReadXyPoint);
            }

            // Multipoint: { "points": [ [x, y], ... ] }
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("points", out var multipoint) &&
                multipoint.ValueKind == JsonValueKind.Array)
            {
                return ReadOnePointPerEntry(multipoint, parameterName, ReadCoordinatePairPoint);
            }

            // Bare single point: { "x", "y" }
            if (TryReadXy(root, out var single))
            {
                return [single];
            }

            // Bare coordinate array: [ [x, y], ... ] or [x, y]
            if (root.ValueKind == JsonValueKind.Array)
            {
                if (TryReadCoordinatePair(root, out var bare))
                {
                    return [bare];
                }

                return ReadOnePointPerEntry(root, parameterName, ReadCoordinatePairPoint);
            }

            throw new NAServerParameterException(
                $"'{parameterName}' JSON did not contain any recognizable points.");
        }
    }

    private static List<RoutePoint> ReadOnePointPerEntry(
        JsonElement entries,
        string parameterName,
        Func<JsonElement, RoutePoint?> readPoint)
    {
        var points = new List<RoutePoint>(entries.GetArrayLength());
        foreach (var entry in entries.EnumerateArray())
        {
            points.Add(readPoint(entry) ?? throw MissingPointGeometry(parameterName, points.Count));
        }

        return points;
    }

    private static NAServerParameterException MissingPointGeometry(string parameterName, int entryIndex)
        => new($"'{parameterName}' entry {entryIndex} does not have a point geometry with numeric 'x' and 'y'; " +
               "every entry must be located so result IDs match input order.");

    private static RoutePoint? ReadFeaturePoint(JsonElement feature)
        => feature.ValueKind == JsonValueKind.Object && feature.TryGetProperty("geometry", out var geometry)
            ? ReadXyPoint(geometry)
            : null;

    private static RoutePoint? ReadXyPoint(JsonElement geometry)
        => TryReadXy(geometry, out var point) ? point : null;

    private static RoutePoint? ReadCoordinatePairPoint(JsonElement coordinate)
        => TryReadCoordinatePair(coordinate, out var point) ? point : null;

    private static bool TryReadXy(JsonElement element, out RoutePoint point)
    {
        point = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("x", out var x) || x.ValueKind != JsonValueKind.Number ||
            !element.TryGetProperty("y", out var y) || y.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        if (!x.TryGetDouble(out var lon) || !y.TryGetDouble(out var lat) ||
            !double.IsFinite(lon) || !double.IsFinite(lat))
        {
            throw new NAServerParameterException("Point coordinates must be finite numbers.");
        }

        point = new RoutePoint(lon, lat);
        return true;
    }

    private static bool TryReadCoordinatePair(JsonElement element, out RoutePoint point)
    {
        point = default;
        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var ordinates = new List<double>(2);
        foreach (var ordinate in element.EnumerateArray())
        {
            if (ordinate.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            if (!ordinate.TryGetDouble(out var value) || !double.IsFinite(value))
            {
                throw new NAServerParameterException("Point coordinates must be finite numbers.");
            }

            ordinates.Add(value);
            if (ordinates.Count == 2)
            {
                break;
            }
        }

        if (ordinates.Count < 2)
        {
            return false;
        }

        point = new RoutePoint(ordinates[0], ordinates[1]);
        return true;
    }

    private static List<RoutePoint> ParseDelimitedPoints(string value, string parameterName)
    {
        var points = new List<RoutePoint>();
        var pairs = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var pair in pairs)
        {
            var ordinates = pair.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (ordinates.Length < 2 ||
                !double.TryParse(ordinates[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                !double.TryParse(ordinates[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
                !double.IsFinite(x) ||
                !double.IsFinite(y))
            {
                throw new NAServerParameterException(
                    $"'{parameterName}' entry '{pair}' is not a valid 'x,y' point.");
            }

            points.Add(new RoutePoint(x, y));
        }

        return points;
    }
}
