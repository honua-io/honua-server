// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using NetTopologySuite;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.Ogc.Common;

internal sealed partial class OgcFeaturesGeometryServices
{
    private const int ShellHeaderSize = 13;

    private bool CanWriteShell(ReadOnlySpan<byte> wkb)
    {
        const int PositionSize = 2 * sizeof(double);
        // Keep scratch rentals at or below 64 KiB, even on large exports.
        return wkb.Length is >= ShellHeaderSize + 4 * PositionSize and <= ShellHeaderSize + 65_536 &&
            wkb[0] == 1 && ReadWkbType(wkb) == OgcGeometryType.Polygon &&
            CanUsePreformattedGeoJson && ReferenceEquals(DefaultServices, NtsGeometryServices.Instance) &&
            DefaultServices.DefaultPrecisionModel.PrecisionModelType == PrecisionModels.Floating &&
            BinaryPrimitives.ReadUInt32LittleEndian(wkb[5..]) == 1 &&
            BinaryPrimitives.ReadUInt32LittleEndian(wkb[9..]) * (long)PositionSize == wkb.Length - ShellHeaderSize &&
            wkb.Slice(ShellHeaderSize, PositionSize).SequenceEqual(wkb[^PositionSize..]);
    }

    private bool TryWriteWkbPolygon(Utf8JsonWriter writer, ReadOnlySpan<byte> wkb, AxisOrder axisOrder)
    {
        if (!CanWriteShell(wkb))
        {
            return false;
        }

        var data = wkb[ShellHeaderSize..];
        var count = data.Length / sizeof(double);
        var coordinates = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var xy = coordinates.AsSpan(0, count);
            if (!TryReadRing(data, xy) || GetShellOrientation(xy) is not { } counterClockwise)
            {
                return false;
            }

            writer.WriteStartObject();
            writer.WriteString("type", "Polygon");
            writer.WriteStartArray("coordinates");
            writer.WriteStartArray();
            var positions = new PositionWriter(writer, axisOrder);
            for (var i = 0; i < xy.Length; i += 2)
            {
                var index = counterClockwise ? i : xy.Length - i - 2;
                positions.Write(xy[index], xy[index + 1]);
            }

            writer.WriteEndArray();
            writer.WriteEndArray();
            writer.WriteEndObject();
            return true;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(coordinates, clearArray: true);
        }
    }

    private bool TryReadRing(ReadOnlySpan<byte> data, Span<double> xy)
    {
        var precision = GeometryOutputProcessor.GetPrecision(_geometryLimits);
        for (var i = 0; i < xy.Length; i++)
        {
            var value = BinaryPrimitives.ReadDoubleLittleEndian(data[(i * sizeof(double))..]);
            if (!double.IsFinite(value))
            {
                return false;
            }

            xy[i] = GeometryOutputProcessor.RoundOrdinate(value, precision);
        }

        return true;
    }

    private static bool? GetShellOrientation(ReadOnlySpan<double> xy)
    {
        // NTS determines winding at the highest point or flat top. For a single
        // peak or two adjacent high vertices, give it just that turn and its
        // neighbours. More complex ties stay with the full geometry reader.
        var first = 0;
        var last = 0;
        for (var i = 2; i < xy.Length - 2; i += 2)
        {
            var height = xy[i + 1].CompareTo(xy[first + 1]);
            if (height > 0)
            {
                first = last = i;
            }
            else if (height == 0)
            {
                last = i;
            }
        }

        if (last - first > 2)
        {
            return null;
        }

        var before = PositionAt(xy, first == 0 ? xy.Length - 4 : first - 2);
        var after = PositionAt(xy, last + 2);
        var peak = PositionAt(xy, first);
        Coordinate[] cap = first == last
            ? [before, peak, after, before]
            : [before, peak, PositionAt(xy, last), after, before];
        return Orientation.IsCCW(cap);
    }

    private static Coordinate PositionAt(ReadOnlySpan<double> xy, int index)
        => new(xy[index], xy[index + 1]);
}
