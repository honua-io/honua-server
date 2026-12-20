// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

internal static class GeoJsonGeometryWriter
{
    public static void Write(Utf8JsonWriter writer, NetTopologySuite.Geometries.Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(geometry);

        switch (geometry)
        {
            case Point point:
                WritePoint(writer, point);
                return;
            case LineString lineString:
                WriteLineString(writer, lineString);
                return;
            case Polygon polygon:
                WritePolygon(writer, polygon);
                return;
            case MultiPoint multiPoint:
                WriteMultiPoint(writer, multiPoint);
                return;
            case MultiLineString multiLineString:
                WriteMultiLineString(writer, multiLineString);
                return;
            case MultiPolygon multiPolygon:
                WriteMultiPolygon(writer, multiPolygon);
                return;
            case GeometryCollection collection:
                WriteGeometryCollection(writer, collection);
                return;
            default:
                throw new NotSupportedException($"Unsupported geometry type '{geometry.GetType().Name}'.");
        }
    }

    private static void WritePoint(Utf8JsonWriter writer, Point point)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "Point");
        writer.WritePropertyName("coordinates");
        if (point.IsEmpty)
        {
            writer.WriteStartArray();
            writer.WriteEndArray();
        }
        else
        {
            WriteCoordinate(writer, point.CoordinateSequence, 0);
        }

        writer.WriteEndObject();
    }

    private static void WriteLineString(Utf8JsonWriter writer, LineString lineString)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "LineString");
        writer.WritePropertyName("coordinates");
        WriteCoordinateSequence(writer, lineString.CoordinateSequence);
        writer.WriteEndObject();
    }

    private static void WritePolygon(Utf8JsonWriter writer, Polygon polygon)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "Polygon");
        writer.WritePropertyName("coordinates");
        WritePolygonRings(writer, polygon);
        writer.WriteEndObject();
    }

    private static void WriteMultiPoint(Utf8JsonWriter writer, MultiPoint multiPoint)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "MultiPoint");
        writer.WritePropertyName("coordinates");
        writer.WriteStartArray();
        for (var i = 0; i < multiPoint.NumGeometries; i++)
        {
            var point = (Point)multiPoint.GetGeometryN(i);
            if (!point.IsEmpty)
            {
                WriteCoordinate(writer, point.CoordinateSequence, 0);
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteMultiLineString(Utf8JsonWriter writer, MultiLineString multiLineString)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "MultiLineString");
        writer.WritePropertyName("coordinates");
        writer.WriteStartArray();
        for (var i = 0; i < multiLineString.NumGeometries; i++)
        {
            WriteCoordinateSequence(writer, ((LineString)multiLineString.GetGeometryN(i)).CoordinateSequence);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteMultiPolygon(Utf8JsonWriter writer, MultiPolygon multiPolygon)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "MultiPolygon");
        writer.WritePropertyName("coordinates");
        writer.WriteStartArray();
        for (var i = 0; i < multiPolygon.NumGeometries; i++)
        {
            WritePolygonRings(writer, (Polygon)multiPolygon.GetGeometryN(i));
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteGeometryCollection(Utf8JsonWriter writer, GeometryCollection collection)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "GeometryCollection");
        writer.WriteStartArray("geometries");
        for (var i = 0; i < collection.NumGeometries; i++)
        {
            Write(writer, collection.GetGeometryN(i));
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WritePolygonRings(Utf8JsonWriter writer, Polygon polygon)
    {
        writer.WriteStartArray();
        if (!polygon.IsEmpty)
        {
            // RFC 7946 §3.1.6: exterior rings are counter-clockwise, interior rings are clockwise.
            WriteExteriorRing(writer, polygon.ExteriorRing.CoordinateSequence);
            for (var i = 0; i < polygon.NumInteriorRings; i++)
            {
                WriteInteriorRing(writer, polygon.GetInteriorRingN(i).CoordinateSequence);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteExteriorRing(Utf8JsonWriter writer, CoordinateSequence sequence)
    {
        var reverse = sequence.Count >= 4 && !Orientation.IsCCW(sequence);
        WriteCoordinateSequence(writer, sequence, reverse ? -1 : 1);
    }

    private static void WriteInteriorRing(Utf8JsonWriter writer, CoordinateSequence sequence)
    {
        var reverse = sequence.Count >= 4 && Orientation.IsCCW(sequence);
        WriteCoordinateSequence(writer, sequence, reverse ? -1 : 1);
    }

    private static void WriteCoordinateSequence(Utf8JsonWriter writer, CoordinateSequence sequence, int step = 1)
    {
        writer.WriteStartArray();
        var start = step > 0 ? 0 : sequence.Count - 1;
        var end = step > 0 ? sequence.Count : -1;
        for (var i = start; i != end; i += step)
        {
            WriteCoordinate(writer, sequence, i);
        }

        writer.WriteEndArray();
    }

    private static void WriteCoordinate(Utf8JsonWriter writer, CoordinateSequence sequence, int index)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(sequence.GetX(index));
        writer.WriteNumberValue(sequence.GetY(index));
        if (sequence.HasZ && double.IsFinite(sequence.GetZ(index)))
        {
            writer.WriteNumberValue(sequence.GetZ(index));
        }

        writer.WriteEndArray();
    }
}
