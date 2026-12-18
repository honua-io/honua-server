// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.Ogc.Common;

internal sealed partial class OgcFeaturesGeometryServices
{
    internal void WriteWkbGeometry(
        Utf8JsonWriter writer,
        byte[]? wkb,
        AxisOrder axisOrder,
        JsonTypeInfo<SimpleGeoJsonGeometry> geometryType)
    {
        if (TryWriteWkbPoint(writer, wkb, axisOrder))
        {
            return;
        }

        if (_wkbReader.Read(wkb!) is not { } source)
        {
            writer.WriteNullValue();
            return;
        }

        var geometry = PrepareGeometry(source, axisOrder);
        // Check the entire shape before starting the object. Unusual coordinates, empty
        // parts and extra dimensions keep the library's existing serialization behavior.
        if (!CanWriteShape(geometry))
        {
            JsonSerializer.Serialize(writer, Materialize(geometry), geometryType);
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("type", geometry.GeometryType);
        writer.WritePropertyName("coordinates");
        WriteShapeCoordinates(writer, geometry);
        writer.WriteEndObject();
    }

    private static bool CanWriteShape(Geometry geometry)
    {
        switch (geometry)
        {
            case LineString line:
                var points = line.CoordinateSequence;
                if (points.Dimension != 2 || points.Count == 0)
                {
                    return false;
                }

                for (var i = 0; i < points.Count; i++)
                {
                    if (!double.IsFinite(points.GetX(i)) || !double.IsFinite(points.GetY(i)))
                    {
                        return false;
                    }
                }

                return true;
            case Polygon polygon:
                if (!CanWriteShape(polygon.ExteriorRing))
                {
                    return false;
                }

                for (var i = 0; i < polygon.NumInteriorRings; i++)
                {
                    if (!CanWriteShape(polygon.GetInteriorRingN(i)))
                    {
                        return false;
                    }
                }

                return true;
            case MultiLineString or MultiPolygon:
                for (var i = 0; i < geometry.NumGeometries; i++)
                {
                    if (!CanWriteShape(geometry.GetGeometryN(i)))
                    {
                        return false;
                    }
                }

                return geometry.NumGeometries > 0;
            default:
                return false;
        }
    }

    private static void WriteShapeCoordinates(Utf8JsonWriter writer, Geometry geometry)
    {
        writer.WriteStartArray();
        switch (geometry)
        {
            case LineString line:
                var points = line.CoordinateSequence;
                for (var i = 0; i < points.Count; i++)
                {
                    writer.WriteStartArray();
                    WriteOrdinate(writer, points.GetX(i));
                    WriteOrdinate(writer, points.GetY(i));
                    writer.WriteEndArray();
                }

                break;
            case Polygon polygon:
                WriteShapeCoordinates(writer, polygon.ExteriorRing);
                for (var i = 0; i < polygon.NumInteriorRings; i++)
                {
                    WriteShapeCoordinates(writer, polygon.GetInteriorRingN(i));
                }

                break;
            case MultiLineString or MultiPolygon:
                for (var i = 0; i < geometry.NumGeometries; i++)
                {
                    WriteShapeCoordinates(writer, geometry.GetGeometryN(i));
                }

                break;
        }

        writer.WriteEndArray();
    }

    private static void WriteOrdinate(Utf8JsonWriter writer, double value)
    {
        // Match the library's decimal suffix on whole-valued doubles, including negative zero.
        if (double.IsInteger(value) && Math.Abs(value) < 1e17)
        {
            Span<byte> buffer = stackalloc byte[32];
            if (value.TryFormat(buffer, out var count, "R", CultureInfo.InvariantCulture) &&
                count <= buffer.Length - 2 &&
                !buffer[..count].ContainsAny((byte)'.', (byte)'E', (byte)'e'))
            {
                ".0"u8.CopyTo(buffer[count..]);
                writer.WriteRawValue(buffer[..(count + 2)], skipInputValidation: true);
                return;
            }
        }

        writer.WriteNumberValue(value);
    }
}
