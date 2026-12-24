// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using Honua.Core.Queries.Filters;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Geometries;

// Every edit protocol closes a polygon ring whose last position does not repeat its first, so the same
// submitted ring is stored the same way whichever door it came through.
public static class RingClosure
{
    public static double[][] Close(double[][] ring)
    {
        ArgumentNullException.ThrowIfNull(ring);
        if (ring.Length == 0 || IsClosed(ring[0], ring[^1]))
        {
            return ring;
        }

        return [.. ring, ring[0]];
    }

    public static Coordinate[] Close(Coordinate[] ring)
    {
        ArgumentNullException.ThrowIfNull(ring);
        if (ring.Length == 0 || ring[0].Equals2D(ring[^1]))
        {
            return ring;
        }

        return [.. ring, ring[0].Copy()];
    }

    public static string CloseGeoJsonRings(string geometryJson)
    {
        ArgumentNullException.ThrowIfNull(geometryJson);
        var geometry = JsonNode.Parse(geometryJson);
        return geometry is JsonObject geometryObject && CloseGeometry(geometryObject)
            ? geometryObject.ToJsonString()
            : geometryJson;
    }

    // A WKB that reads strictly is returned unchanged; one that fails only on an unclosed ring is rewritten closed.
    public static byte[] CloseWkbRings(byte[] wkb)
    {
        ArgumentNullException.ThrowIfNull(wkb);
        try
        {
            _ = FilterParserGeometryGuard.ParseWkbGeometryStrict(wkb, "WKB geometry");
            return wkb;
        }
        catch (Exception strictFailure) when (strictFailure is ArgumentException or ParseException)
        {
            return TryRewriteWithClosedRings(wkb) ?? wkb;
        }
    }

    private static byte[]? TryRewriteWithClosedRings(byte[] wkb)
    {
        try
        {
            var repaired = FilterParserGeometryGuard.ParseWkbGeometryLenient(wkb, "WKB geometry");
            if (!EveryRingHasThreeDistinctPositions(repaired))
            {
                return null;
            }

            var emitZ = repaired.Coordinates.Any(coordinate => !double.IsNaN(coordinate.Z));
            var emitM = repaired.Coordinates.Any(coordinate => !double.IsNaN(coordinate.M));
            return new GeometryWkbWriter { EmbedsSrid = repaired.SRID > 0, WritesZ = emitZ, WritesM = emitM }.Write(repaired);
        }
        catch (Exception repairFailure) when (repairFailure is ArgumentException or ParseException)
        {
            return null;
        }
    }

    // The repairing reader also pads rings that are too short; only a missing closing position is repaired here.
    private static bool EveryRingHasThreeDistinctPositions(Geometry geometry)
    {
        for (var index = 0; index < geometry.NumGeometries; index++)
        {
            var member = geometry.GetGeometryN(index);
            if (member is Polygon polygon)
            {
                if (polygon.IsEmpty)
                {
                    continue;
                }

                foreach (var ring in polygon.InteriorRings.Prepend(polygon.ExteriorRing))
                {
                    if (ring.Coordinates.Select(coordinate => (coordinate.X, coordinate.Y)).Distinct().Count() < 3)
                    {
                        return false;
                    }
                }
            }
            else if (member is GeometryCollection && !EveryRingHasThreeDistinctPositions(member))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsClosed(double[] first, double[] last)
        => first.Length >= 2 && last.Length >= 2 && new Coordinate(first[0], first[1]).Equals2D(new Coordinate(last[0], last[1]));

    private static bool CloseGeometry(JsonObject geometry)
    {
        if (geometry["type"] is not JsonValue typeValue || !typeValue.TryGetValue(out string? type))
        {
            return false;
        }

        switch (type)
        {
            case "Polygon":
                return ClosePolygon(geometry["coordinates"] as JsonArray);
            case "MultiPolygon":
                var polygonChanged = false;
                foreach (var polygon in (geometry["coordinates"] as JsonArray)?.OfType<JsonArray>() ?? [])
                {
                    polygonChanged |= ClosePolygon(polygon);
                }

                return polygonChanged;
            case "GeometryCollection":
                var memberChanged = false;
                foreach (var member in (geometry["geometries"] as JsonArray)?.OfType<JsonObject>() ?? [])
                {
                    memberChanged |= CloseGeometry(member);
                }

                return memberChanged;
            default:
                return false;
        }
    }

    private static bool ClosePolygon(JsonArray? rings)
    {
        var changed = false;
        foreach (var ring in rings?.OfType<JsonArray>() ?? [])
        {
            if (ring.Count == 0 || IsClosed(ring[0], ring[^1]))
            {
                continue;
            }

            ring.Add(ring[0]!.DeepClone());
            changed = true;
        }

        return changed;
    }

    private static bool IsClosed(JsonNode? first, JsonNode? last)
        => first is JsonArray { Count: >= 2 } firstPosition
            && last is JsonArray { Count: >= 2 } lastPosition
            && ReadOrdinate(firstPosition[0]) is { } firstX && ReadOrdinate(lastPosition[0]) is { } lastX
            && ReadOrdinate(firstPosition[1]) is { } firstY && ReadOrdinate(lastPosition[1]) is { } lastY
            ? new Coordinate(firstX, firstY).Equals2D(new Coordinate(lastX, lastY))
            : true;

    private static double? ReadOrdinate(JsonNode? node)
        => node is JsonValue ordinate && ordinate.TryGetValue(out double value) ? value : null;
}
