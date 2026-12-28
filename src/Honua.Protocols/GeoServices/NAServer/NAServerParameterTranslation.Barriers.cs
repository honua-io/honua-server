// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Routing.Features.Routing.Domain;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.GeoServices.NAServer;

internal static partial class NAServerParameterTranslation
{
    public static IReadOnlyList<RouteBarrier> ParseBarriers(
        IReadOnlyDictionary<string, string> parameters,
        NAServerInputCaps caps)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var barriers = new List<RouteBarrier>();
        var used = new BarrierInput();
        AppendBarriers(barriers, GetValue(parameters, "barriers"), RouteBarrierKind.Point, "barriers", caps, used);
        AppendBarriers(barriers, GetValue(parameters, "polylineBarriers"), RouteBarrierKind.Line, "polylineBarriers", caps, used);
        AppendBarriers(barriers, GetValue(parameters, "polygonBarriers"), RouteBarrierKind.Polygon, "polygonBarriers", caps, used);

        if (barriers.Count > caps.MaxBarriers)
        {
            throw new NAServerParameterException(
                $"barrier count {barriers.Count} exceeds the maximum of {caps.MaxBarriers}.");
        }

        return barriers;
    }

    private static void AppendBarriers(
        List<RouteBarrier> sink,
        string? value,
        RouteBarrierKind kind,
        string parameterName,
        NAServerInputCaps caps,
        BarrierInput used)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(value.Trim());
        }
        catch (JsonException ex)
        {
            throw new NAServerParameterException(
                $"'{parameterName}' is not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;

            // GSR FeatureSet: { "features": [ { "geometry": {...} }, ... ] }.
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("features", out var features) &&
                features.ValueKind == JsonValueKind.Array)
            {
                var featureIndex = 0;
                foreach (var feature in features.EnumerateArray())
                {
                    if (feature.ValueKind != JsonValueKind.Object ||
                        !feature.TryGetProperty("geometry", out var geometry))
                    {
                        throw new NAServerParameterException(
                            $"'{parameterName}' feature {featureIndex} has no geometry; every barrier feature must be located.");
                    }

                    RejectBarrierCostAttributes(feature, parameterName);
                    featureIndex++;
                    if (sink.Count >= caps.MaxBarriers)
                    {
                        throw new NAServerParameterException(
                            $"barrier count {sink.Count + 1} exceeds the maximum of {caps.MaxBarriers}.");
                    }

                    sink.Add(new RouteBarrier(kind, GeoServicesGeometryToGeoJson(geometry, kind, parameterName, caps, used)));
                }

                return;
            }

            if (sink.Count >= caps.MaxBarriers)
            {
                throw new NAServerParameterException(
                    $"barrier count {sink.Count + 1} exceeds the maximum of {caps.MaxBarriers}.");
            }

            // A bare geometry object (no FeatureSet wrapper).
            sink.Add(new RouteBarrier(kind, GeoServicesGeometryToGeoJson(root, kind, parameterName, caps, used)));
        }
    }

    private static string GeoServicesGeometryToGeoJson(
        JsonElement geometry,
        RouteBarrierKind kind,
        string parameterName,
        NAServerInputCaps caps,
        BarrierInput used)
    {
        if (geometry.ValueKind != JsonValueKind.Object)
        {
            throw new NAServerParameterException($"'{parameterName}' contains a non-object geometry.");
        }

        return kind switch
        {
            RouteBarrierKind.Point => PointToGeoJson(geometry, parameterName, caps, used),
            RouteBarrierKind.Line => PathsToGeoJson(geometry, parameterName, caps, used),
            RouteBarrierKind.Polygon => RingsToGeoJson(geometry, parameterName, caps, used),
            _ => throw new NAServerParameterException($"'{parameterName}' has an unsupported barrier kind."),
        };
    }

    private static string PointToGeoJson(
        JsonElement geometry,
        string parameterName,
        NAServerInputCaps caps,
        BarrierInput used)
    {
        if (!geometry.TryGetProperty("x", out var x) || x.ValueKind != JsonValueKind.Number ||
            !geometry.TryGetProperty("y", out var y) || y.ValueKind != JsonValueKind.Number)
        {
            throw new NAServerParameterException($"'{parameterName}' point geometry must have numeric 'x' and 'y'.");
        }

        if (!x.TryGetDouble(out var xv) || !y.TryGetDouble(out var yv) ||
            !double.IsFinite(xv) || !double.IsFinite(yv))
        {
            throw new NAServerParameterException($"'{parameterName}' point geometry coordinates must be finite numbers.");
        }

        used.Vertices++;
        if (used.Vertices > caps.MaxTotalBarrierVertices)
        {
            throw new NAServerParameterException(
                $"'{parameterName}' total barrier vertex count exceeds the maximum of {caps.MaxTotalBarrierVertices}.");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"type\":\"Point\",\"coordinates\":[{xv},{yv}]}}");
    }

    private static string PathsToGeoJson(
        JsonElement geometry,
        string parameterName,
        NAServerInputCaps caps,
        BarrierInput used)
    {
        if (!geometry.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Array)
        {
            throw new NAServerParameterException($"'{parameterName}' polyline geometry must have a 'paths' array.");
        }

        var builder = new StringBuilder("{\"type\":\"MultiLineString\",\"coordinates\":");
        AppendPositionLists(builder, ReadCoordinateParts(paths, parameterName, caps, used));
        return builder.Append('}').ToString();
    }

    private static Geometry AssemblePolygons(double[][][] rings, string parameterName, BarrierInput used)
    {
        try
        {
            return GeoServicesGeometryConverter.ConvertWithinBudget(
                new GeoServicesGeometry { Rings = rings },
                srid: null,
                used.Conversion);
        }
        catch (ArgumentException)
        {
            throw new NAServerParameterException($"'{parameterName}' polygon geometry has no valid ring or is too complex.");
        }
    }

    // GeoServices rings carry shells and holes in one list, so they are assembled into polygons
    // first: a second outer ring is its own closed area, not a hole outside the first shell.
    private static string RingsToGeoJson(
        JsonElement geometry,
        string parameterName,
        NAServerInputCaps caps,
        BarrierInput used)
    {
        if (!geometry.TryGetProperty("rings", out var rings) || rings.ValueKind != JsonValueKind.Array)
        {
            throw new NAServerParameterException($"'{parameterName}' polygon geometry must have a 'rings' array.");
        }

        var ringCoordinates = ReadCoordinateParts(rings, parameterName, caps, used);
        var polygonal = AssemblePolygons(ringCoordinates, parameterName, used);
        var builder = new StringBuilder("{\"type\":\"MultiPolygon\",\"coordinates\":[");
        for (var index = 0; index < polygonal.NumGeometries; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            var polygon = (Polygon)polygonal.GetGeometryN(index);
            AppendPositionLists(
                builder,
                polygon.Holes.Prepend(polygon.Shell).Select(ring => ring.Coordinates.Select(c => new[] { c.X, c.Y }).ToArray()));
        }

        return builder.Append("]}").ToString();
    }

    private static void AppendPositionLists(StringBuilder builder, IEnumerable<double[][]> positionLists)
    {
        builder.Append('[');
        builder.AppendJoin(',', positionLists.Select(positions =>
            "[" + string.Join(',', positions.Select(position =>
                string.Create(CultureInfo.InvariantCulture, $"[{position[0]},{position[1]}]"))) + "]"));
        builder.Append(']');
    }

    private static double[][][] ReadCoordinateParts(
        JsonElement partArray,
        string parameterName,
        NAServerInputCaps caps,
        BarrierInput used)
    {
        var maxParts = caps.MaxPartsPerBarrier > 0 ? caps.MaxPartsPerBarrier : RoutingBarrierValidation.DefaultMaxPartsPerBarrier;
        var maxPerBarrier = caps.MaxVerticesPerBarrier > 0 ? caps.MaxVerticesPerBarrier : RoutingBarrierValidation.DefaultMaxVerticesPerBarrier;
        var maxTotal = caps.MaxTotalBarrierVertices > 0 ? caps.MaxTotalBarrierVertices : RoutingBarrierValidation.DefaultMaxTotalBarrierVertices;

        var parts = new List<double[][]>();
        var barrierVertices = 0;
        foreach (var part in partArray.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Array)
            {
                throw new NAServerParameterException($"'{parameterName}' contains a malformed coordinate part.");
            }

            if (parts.Count >= maxParts)
            {
                throw new NAServerParameterException(
                    $"'{parameterName}' part/ring count exceeds the maximum of {maxParts}.");
            }

            var vertices = new List<double[]>();
            foreach (var vertex in part.EnumerateArray())
            {
                vertices.Add(ReadVertex(vertex, parameterName));

                barrierVertices++;
                if (barrierVertices > maxPerBarrier)
                {
                    throw new NAServerParameterException(
                        $"'{parameterName}' barrier vertex count exceeds the maximum of {maxPerBarrier}.");
                }

                used.Vertices++;
                if (used.Vertices > maxTotal)
                {
                    throw new NAServerParameterException(
                        $"'{parameterName}' total barrier vertex count exceeds the maximum of {maxTotal}.");
                }
            }

            parts.Add([.. vertices]);
        }

        return [.. parts];
    }

    private static double[] ReadVertex(JsonElement vertex, string parameterName)
    {
        if (vertex.ValueKind != JsonValueKind.Array)
        {
            throw new NAServerParameterException($"'{parameterName}' contains a malformed vertex.");
        }

        var (xv, yv) = ReadVertexXy(vertex, parameterName);
        if (!double.IsFinite(xv) || !double.IsFinite(yv))
        {
            throw new NAServerParameterException($"'{parameterName}' vertex coordinates must be finite.");
        }

        return [xv, yv];
    }

    private static (double X, double Y) ReadVertexXy(JsonElement vertex, string parameterName)
    {
        double? vx = null;
        double? vy = null;
        foreach (var ordinate in vertex.EnumerateArray())
        {
            if (ordinate.ValueKind != JsonValueKind.Number)
            {
                break;
            }

            if (!ordinate.TryGetDouble(out var parsed))
            {
                throw new NAServerParameterException($"'{parameterName}' vertex coordinates must be valid numbers.");
            }

            if (vx is null)
            {
                vx = parsed;
            }
            else
            {
                vy = parsed;
                break;
            }
        }

        return vx is { } x && vy is { } y
            ? (x, y)
            : throw new NAServerParameterException($"'{parameterName}' vertex is missing x/y ordinates.");
    }
}
