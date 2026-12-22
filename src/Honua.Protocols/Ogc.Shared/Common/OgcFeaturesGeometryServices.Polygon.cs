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
    private const int PolygonHeaderSize = 9;
    private const int PolygonPositionSize = 2 * sizeof(double);

    private enum RingTraversal
    {
        Forward,
        Reverse
    }

    private readonly record struct PackedRing(int Start, int Length, RingTraversal Traversal)
    {
        public void Write(Utf8JsonWriter writer, ReadOnlySpan<double> coordinates, AxisOrder axisOrder)
        {
            var xy = coordinates.Slice(Start, Length);
            writer.WriteStartArray();
            var positions = new PositionWriter(writer, axisOrder);
            for (var i = 0; i < xy.Length; i += 2)
            {
                var index = Traversal == RingTraversal.Reverse ? xy.Length - i - 2 : i;
                positions.Write(xy[index], xy[index + 1]);
            }

            writer.WriteEndArray();
        }
    }

    private int GetPackedRingCount(ReadOnlySpan<byte> wkb)
    {
        const int MaxRings = 8;
        if (wkb.Length < PolygonHeaderSize || wkb[0] != 1 || ReadWkbType(wkb) != OgcGeometryType.Polygon ||
            !CanUsePreformattedGeoJson || !ReferenceEquals(DefaultServices, NtsGeometryServices.Instance) ||
            DefaultServices.DefaultPrecisionModel.PrecisionModelType != PrecisionModels.Floating)
        {
            return 0;
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(wkb[5..]);
        return count is > 0 and <= MaxRings ? count : 0;
    }

    private bool TryWriteWkbPolygon(Utf8JsonWriter writer, ReadOnlySpan<byte> wkb, AxisOrder axisOrder)
    {
        var ringCount = GetPackedRingCount(wkb);
        // Exclude the point counts from the pooled scratch rental and keep it at or below 64 KiB.
        var coordinateBytes = wkb.Length - PolygonHeaderSize - ringCount * sizeof(int);
        if (ringCount == 0 || coordinateBytes < ringCount * 4 * PolygonPositionSize ||
            coordinateBytes > 65_536 || coordinateBytes % PolygonPositionSize != 0)
        {
            return false;
        }

        Span<PackedRing> rings = stackalloc PackedRing[ringCount];
        var coordinates = ArrayPool<double>.Shared.Rent(coordinateBytes / sizeof(double));
        try
        {
            var xy = coordinates.AsSpan(0, coordinateBytes / sizeof(double));
            if (!TryReadRings(wkb[PolygonHeaderSize..], xy, rings))
            {
                return false;
            }

            writer.WriteStartObject();
            writer.WriteString("type", "Polygon");
            writer.WriteStartArray("coordinates");
            foreach (var ring in rings)
            {
                ring.Write(writer, xy, axisOrder);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            return true;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(coordinates, clearArray: true);
        }
    }

    private bool TryReadRings(ReadOnlySpan<byte> data, Span<double> xy, Span<PackedRing> rings)
    {
        var offset = 0;
        for (var i = 0; i < rings.Length; i++)
        {
            if (data.Length < sizeof(int))
            {
                return false;
            }

            var count = BinaryPrimitives.ReadInt32LittleEndian(data);
            data = data[sizeof(int)..];
            if (count < 4 || count > data.Length / PolygonPositionSize || count > (xy.Length - offset) / 2)
            {
                return false;
            }

            var points = data[..(count * PolygonPositionSize)];
            var ring = xy.Slice(offset, count * 2);
            if (!points[..PolygonPositionSize].SequenceEqual(points[^PolygonPositionSize..]) ||
                !TryReadRing(points, ring) || GetRingOrientation(ring) is not { } counterClockwise)
            {
                return false;
            }

            // Normalize the exterior counterclockwise and holes clockwise before swapping axes.
            var traversal = counterClockwise == (i == 0) ? RingTraversal.Forward : RingTraversal.Reverse;
            rings[i] = new PackedRing(offset, ring.Length, traversal);
            data = data[points.Length..];
            offset += ring.Length;
        }

        return data.IsEmpty;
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

    private static bool? GetRingOrientation(ReadOnlySpan<double> xy)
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
