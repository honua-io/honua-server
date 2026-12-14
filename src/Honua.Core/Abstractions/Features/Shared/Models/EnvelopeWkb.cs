// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;

namespace Honua.Core.Features.Shared.Models;

// Little-endian 2D WKB. The filter carries the SRID separately.
internal static class EnvelopeWkb
{
    private const byte LittleEndianByteOrder = 1;
    private const uint WkbPolygon = 3;
    private const uint WkbMultiPolygon = 6;
    private const int RingPointCount = 5;
    private const int GeometryHeaderSize = 1 + 4 + 4;
    private const int PolygonSize = GeometryHeaderSize + 4 + (RingPointCount * 2 * sizeof(double));

    public static byte[] Polygon(BoundingBox envelope)
    {
        var wkb = new byte[PolygonSize];
        WritePolygon(wkb, envelope);
        return wkb;
    }

    public static byte[] MultiPolygon(BoundingBox first, BoundingBox second)
    {
        var wkb = new byte[GeometryHeaderSize + (2 * PolygonSize)];
        WriteHeader(wkb, WkbMultiPolygon, count: 2);
        WritePolygon(wkb.AsSpan(GeometryHeaderSize), first);
        WritePolygon(wkb.AsSpan(GeometryHeaderSize + PolygonSize), second);
        return wkb;
    }

    private static void WritePolygon(Span<byte> polygon, BoundingBox envelope)
    {
        WriteHeader(polygon, WkbPolygon, count: 1);
        BinaryPrimitives.WriteUInt32LittleEndian(polygon[GeometryHeaderSize..], RingPointCount);
        ReadOnlySpan<double> ring =
        [
            envelope.MinX, envelope.MinY,
            envelope.MaxX, envelope.MinY,
            envelope.MaxX, envelope.MaxY,
            envelope.MinX, envelope.MaxY,
            envelope.MinX, envelope.MinY
        ];
        var ordinates = polygon[(GeometryHeaderSize + 4)..];
        for (var i = 0; i < ring.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(ordinates[(i * sizeof(double))..], ring[i]);
        }
    }

    private static void WriteHeader(Span<byte> geometry, uint geometryType, uint count)
    {
        geometry[0] = LittleEndianByteOrder;
        BinaryPrimitives.WriteUInt32LittleEndian(geometry[1..], geometryType);
        BinaryPrimitives.WriteUInt32LittleEndian(geometry[5..], count);
    }
}
