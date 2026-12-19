// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.Ogc.Common;

internal sealed partial class OgcFeaturesGeometryServices
{
    internal void WriteWkbGeometry(
        Utf8JsonWriter writer,
        byte[]? wkb,
        in OgcGeoJsonMemberWriter members)
    {
        if (TryWriteWkbPoint(writer, wkb, members.AxisOrder))
        {
            return;
        }

        if (_wkbReader.Read(wkb!) is not { } source)
        {
            writer.WriteNullValue();
            return;
        }

        var geometry = ApplyLimits(source);
        // Check the entire shape before starting the object. Unusual coordinates, empty
        // parts and extra dimensions keep the library's existing serialization behavior.
        if (!CanWriteShape(geometry))
        {
            JsonSerializer.Serialize(writer, Materialize(NormalizeGeometry(geometry, members.AxisOrder)), members.GeometryType);
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("type", geometry.GeometryType);
        writer.WritePropertyName("coordinates");
        WriteShapeCoordinates(writer, geometry, members.AxisOrder == AxisOrder.NorthEast);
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

    private static void WriteShapeCoordinates(Utf8JsonWriter writer, Geometry geometry, bool swapAxes)
    {
        if (geometry is LineString line)
        {
            WriteLine(writer, line.CoordinateSequence, swapAxes, reverse: false);
            return;
        }

        writer.WriteStartArray();
        if (geometry is Polygon polygon)
        {
            WriteRing(writer, polygon.ExteriorRing, swapAxes, wantCcw: true);
            for (var i = 0; i < polygon.NumInteriorRings; i++)
            {
                WriteRing(writer, polygon.GetInteriorRingN(i), swapAxes, wantCcw: false);
            }
        }
        else
        {
            // CanWriteShape admits only multi-lines and multi-polygons here.
            for (var i = 0; i < geometry.NumGeometries; i++)
            {
                WriteShapeCoordinates(writer, geometry.GetGeometryN(i), swapAxes);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteRing(Utf8JsonWriter writer, LineString ring, bool swapAxes, bool wantCcw)
    {
        // Match RingOrientationNormalizer in canonical XY, after applying limits.
        // Iterating backwards avoids copying a ring just to change its winding.
        var points = ring.CoordinateSequence;
        var reverse = points.Count >= 4 && Orientation.IsCCW(points) != wantCcw;
        WriteLine(writer, points, swapAxes, reverse);
    }

    private static void WriteLine(Utf8JsonWriter writer, CoordinateSequence points, bool swapAxes, bool reverse)
    {
        writer.WriteStartArray();
        var options = writer.Options;
        // A raw position bypasses WriteStartArray's depth check and indentation.
        var canWritePair = !options.Indented &&
            writer.CurrentDepth < (options.MaxDepth == 0 ? 1000 : options.MaxDepth);
        for (var i = 0; i < points.Count; i++)
        {
            var index = reverse ? points.Count - i - 1 : i;
            var x = points.GetX(index);
            var y = points.GetY(index);
            WritePosition(writer, swapAxes ? y : x, swapAxes ? x : y, canWritePair);
        }

        writer.WriteEndArray();
    }

    private static void WritePosition(Utf8JsonWriter writer, double x, double y, bool canWritePair)
    {
        // Two signed decimals of at most 16 bytes, a comma and two brackets.
        Span<byte> pair = stackalloc byte[35];
        if (canWritePair && TryDigits(x, pair[1..], out var first) &&
            TryDigits(y, pair[(first + 2)..], out var second))
        {
            pair[0] = (byte)'[';
            pair[first + 1] = (byte)',';
            pair[first + second + 2] = (byte)']';
            writer.WriteRawValue(pair[..(first + second + 3)], skipInputValidation: true);
            return;
        }

        writer.WriteStartArray();
        WriteOrdinate(writer, x);
        WriteOrdinate(writer, y);
        writer.WriteEndArray();
    }

    private static bool TryDigits(double value, Span<byte> dst, out int length)
    {
        length = 0;
        var magnitude = Math.Abs(value);
        if (magnitude is < 0.0001 or >= 1_000_000 || double.IsInteger(value))
        {
            return false;
        }

        // Double spacing is less than 1e-8 here. Only write the trimmed decimal
        // if it reconstructs the exact original value.
        const double Scale = 100_000_000;
        var scaled = (ulong)Math.Round(magnitude * Scale);
        if (BitConverter.DoubleToUInt64Bits(magnitude) != BitConverter.DoubleToUInt64Bits(scaled / Scale))
        {
            return false;
        }

        dst[0] = (byte)'-';
        var start = value < 0 ? 1 : 0;
        if (!scaled.TryFormat(dst[(start + 1)..], out var count, "D9", CultureInfo.InvariantCulture))
        {
            return false;
        }

        var end = start + count + 1;
        var point = end - 9;
        dst[(start + 1)..(point + 1)].CopyTo(dst[start..]);
        dst[point] = (byte)'.';
        while (dst[end - 1] == (byte)'0')
        {
            end--;
        }

        length = end;
        return true;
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
