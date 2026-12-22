// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using NetTopologySuite;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Implementation;
using NetTopologySuite.IO;

namespace Honua.Protocols.Ogc.Common;

internal sealed partial class OgcFeaturesGeometryServices
{
    // Share NTS's factory cache across requests. The readers themselves stay request scoped.
    private static readonly NtsGeometryServices DefaultServices = NtsGeometryServices.Instance;
    private static readonly NtsGeometryServices PackedLineServices = new(
        PackedCoordinateSequenceFactory.DoubleFactory, DefaultServices.DefaultPrecisionModel, DefaultServices.DefaultSRID);
    private WKBReader? _packedLineReader;

    private WKBReader SelectShapeReader(ReadOnlySpan<byte> wkb)
    {
        if (_geometryLimits.SimplifyTolerance is > 0 ||
            ReadWkbType(wkb) is not (OgcGeometryType.LineString or OgcGeometryType.MultiLineString) ||
            !ReferenceEquals(DefaultServices, NtsGeometryServices.Instance))
        {
            return DefaultReader;
        }

        // Lines are read by index. Polygon orientation checks also access Coordinate objects.
        return _packedLineReader ??= new WKBReader(PackedLineServices);
    }

    internal void WriteWkbGeometry(
        Utf8JsonWriter writer,
        byte[]? wkb,
        in OgcGeoJsonMemberWriter members)
    {
        if (TryWriteWkbPoint(writer, wkb, members.AxisOrder) ||
            TryWriteWkbLine(writer, wkb, members.AxisOrder) ||
            TryWriteWkbPolygon(writer, wkb, members.AxisOrder))
        {
            return;
        }

        if (SelectShapeReader(wkb).Read(wkb!) is not { } source)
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
        new ShapeCoordinateWriter(writer, members.AxisOrder).Write(geometry);
        writer.WriteEndObject();
    }

    private bool TryWriteWkbLine(Utf8JsonWriter writer, ReadOnlySpan<byte> wkb, AxisOrder axisOrder)
    {
        const int HeaderSize = 9;
        const int PositionSize = 2 * sizeof(double);
        if (wkb.Length < HeaderSize + 2 * PositionSize || wkb[0] != 1 ||
            ReadWkbType(wkb) != OgcGeometryType.LineString ||
            !CanUsePreformattedGeoJson || !ReferenceEquals(DefaultServices, NtsGeometryServices.Instance) ||
            DefaultServices.DefaultPrecisionModel.PrecisionModelType != PrecisionModels.Floating ||
            BinaryPrimitives.ReadUInt32LittleEndian(wkb[5..]) * (long)PositionSize != wkb.Length - HeaderSize)
        {
            return false;
        }

        // Fall back before emitting any JSON if even the last ordinate needs library handling.
        var points = wkb[HeaderSize..];
        for (var i = 0; i < points.Length; i += sizeof(double))
        {
            if (!double.IsFinite(BinaryPrimitives.ReadDoubleLittleEndian(points[i..])))
            {
                return false;
            }
        }

        var precision = GeometryOutputProcessor.GetPrecision(_geometryLimits);
        writer.WriteStartObject();
        writer.WriteString("type", "LineString");
        writer.WriteStartArray("coordinates");
        var positions = new PositionWriter(writer, axisOrder);
        for (var i = 0; i < points.Length; i += PositionSize)
        {
            var x = BinaryPrimitives.ReadDoubleLittleEndian(points[i..]);
            var y = BinaryPrimitives.ReadDoubleLittleEndian(points[(i + sizeof(double))..]);
            positions.Write(GeometryOutputProcessor.RoundOrdinate(x, precision), GeometryOutputProcessor.RoundOrdinate(y, precision));
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    private static bool CanWriteShape(Geometry geometry) => geometry switch
    {
        LineString line => CanWriteLine(line.CoordinateSequence),
        Polygon polygon => CanWritePolygon(polygon),
        MultiLineString or MultiPolygon => CanWriteParts(geometry),
        _ => false
    };

    private static bool CanWriteLine(CoordinateSequence points)
    {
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
    }

    private static bool CanWritePolygon(Polygon polygon)
    {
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
    }

    private static bool CanWriteParts(Geometry geometry)
    {
        for (var i = 0; i < geometry.NumGeometries; i++)
        {
            if (!CanWriteShape(geometry.GetGeometryN(i)))
            {
                return false;
            }
        }

        return geometry.NumGeometries > 0;
    }

    private enum LineRole
    {
        LineString,
        ExteriorRing,
        InteriorRing
    }

    private readonly struct ShapeCoordinateWriter(Utf8JsonWriter writer, AxisOrder axisOrder)
    {
        public void Write(Geometry geometry)
        {
            if (geometry is LineString line)
            {
                WriteLine(line.CoordinateSequence, LineRole.LineString);
                return;
            }

            writer.WriteStartArray();
            if (geometry is Polygon polygon)
            {
                WriteLine(polygon.ExteriorRing.CoordinateSequence, LineRole.ExteriorRing);
                for (var i = 0; i < polygon.NumInteriorRings; i++)
                {
                    WriteLine(polygon.GetInteriorRingN(i).CoordinateSequence, LineRole.InteriorRing);
                }
            }
            else
            {
                // CanWriteShape admits only multi-lines and multi-polygons here.
                for (var i = 0; i < geometry.NumGeometries; i++)
                {
                    Write(geometry.GetGeometryN(i));
                }
            }

            writer.WriteEndArray();
        }

        private void WriteLine(CoordinateSequence points, LineRole role)
        {
            // Match RingOrientationNormalizer in canonical XY, after applying limits.
            // Iterating backwards avoids copying a ring just to change its winding.
            var reverse = role != LineRole.LineString && points.Count >= 4 &&
                Orientation.IsCCW(points) != (role == LineRole.ExteriorRing);
            writer.WriteStartArray();
            var positions = new PositionWriter(writer, axisOrder);
            for (var i = 0; i < points.Count; i++)
            {
                var index = reverse ? points.Count - i - 1 : i;
                positions.Write(points.GetX(index), points.GetY(index));
            }

            writer.WriteEndArray();
        }
    }

    private readonly struct PositionWriter(Utf8JsonWriter writer, AxisOrder axisOrder)
    {
        private readonly bool _swapAxes = axisOrder == AxisOrder.NorthEast;
        private readonly bool _canWritePair = CanWritePair(writer);

        private static bool CanWritePair(Utf8JsonWriter output)
        {
            // A raw position bypasses WriteStartArray's depth check and indentation.
            var options = output.Options;
            return !options.Indented && output.CurrentDepth < (options.MaxDepth == 0 ? 1000 : options.MaxDepth);
        }

        public void Write(double x, double y)
        {
            var first = _swapAxes ? y : x;
            var second = _swapAxes ? x : y;
            if (!_canWritePair || !TryWriteRawPosition(writer, first, second))
            {
                writer.WriteStartArray();
                WriteOrdinate(writer, first);
                WriteOrdinate(writer, second);
                writer.WriteEndArray();
            }
        }
    }

    private static bool TryWriteRawPosition(Utf8JsonWriter writer, double x, double y)
    {
        // Two signed decimals of at most 16 bytes, a comma and two brackets.
        Span<byte> pair = stackalloc byte[35];
        var first = FormatDigits(x, pair[1..]);
        if (first == 0)
        {
            return false;
        }

        var second = FormatDigits(y, pair[(first + 2)..]);
        if (second == 0)
        {
            return false;
        }

        pair[0] = (byte)'[';
        pair[first + 1] = (byte)',';
        pair[first + second + 2] = (byte)']';
        writer.WriteRawValue(pair[..(first + second + 3)], skipInputValidation: true);
        return true;
    }

    private static int FormatWholeOrdinate(double value, Span<byte> dst)
    {
        // Up to 13 digits leave room for the sign and .0 in the 16-byte ordinate.
        // Test the sign separately to preserve negative zero.
        var magnitude = Math.Abs(value);
        var sign = double.IsNegative(value) ? 1 : 0;
        dst[0] = (byte)'-';
        if (magnitude >= 1e13 ||
            !((ulong)magnitude).TryFormat(dst[sign..^2], out var digits, provider: CultureInfo.InvariantCulture))
        {
            return 0;
        }

        ".0"u8.CopyTo(dst[(sign + digits)..]);
        return sign + digits + 2;
    }

    private static int FormatDigits(double value, Span<byte> dst)
    {
        if (double.IsInteger(value))
        {
            return FormatWholeOrdinate(value, dst);
        }

        var magnitude = Math.Abs(value);
        if (magnitude is < 0.0001 or >= 1_000_000)
        {
            return 0;
        }

        // Double spacing is less than 1e-8 here. Only write the trimmed decimal
        // if it reconstructs the exact original value.
        const double Scale = 100_000_000;
        var scaled = (ulong)Math.Round(magnitude * Scale);
        if (BitConverter.DoubleToUInt64Bits(magnitude) != BitConverter.DoubleToUInt64Bits(scaled / Scale))
        {
            return 0;
        }

        return FormatScaledOrdinate(scaled, value < 0 ? 1 : 0, dst);
    }

    private static int FormatScaledOrdinate(ulong scaled, int start, Span<byte> dst)
    {
        dst[0] = (byte)'-';
        // A temporary leading 1 keeps all eight decimal places for values below one.
        var belowOne = scaled < 100_000_000;
        var padded = belowOne ? scaled + 100_000_000 : scaled;
        if (!padded.TryFormat(dst[start..^1], out var count, provider: CultureInfo.InvariantCulture))
        {
            return 0;
        }

        if (belowOne)
        {
            dst[start] = (byte)'0';
        }

        var end = start + count + 1;
        var point = end - 9;
        // Make room for the decimal point by shifting the eight fractional digits together.
        dst.Slice(point, 8).CopyTo(dst[(point + 1)..]);
        dst[point] = (byte)'.';
        while (dst[end - 1] == (byte)'0')
        {
            end--;
        }

        return end;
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
