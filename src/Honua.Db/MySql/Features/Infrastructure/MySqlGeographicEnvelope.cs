// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;

namespace Honua.Db.MySql.Features.Infrastructure;

// MySQL joins geographic polygon vertices by the shorter geodesic, so an envelope ring spanning
// more than 180 degrees of longitude selects the complementary longitudes instead (a world bbox
// matches nothing). Splitting it at its centre meridian keeps every piece at most 180 degrees wide.
internal static class MySqlGeographicEnvelope
{
    private const double MaxUnambiguousLongitudeSpan = 180.0;
    private const byte LittleEndianByteOrder = 1;
    private const uint WkbPolygon = 3;
    private const uint WkbMultiPolygon = 6;
    private const int RingPointCount = 5;

    public static bool NeedsSplit(double minX, double maxX)
        => maxX - minX > MaxUnambiguousLongitudeSpan;

    public static byte[] SplitAtCentreMeridian(double minX, double minY, double maxX, double maxY)
    {
        var centreX = minX + ((maxX - minX) / 2);
        const int headerSize = 1 + 4 + 4;
        const int polygonSize = 1 + 4 + 4 + 4 + (RingPointCount * 2 * sizeof(double));
        var wkb = new byte[headerSize + (2 * polygonSize)];
        var offset = WriteHeader(wkb, 0, WkbMultiPolygon, count: 2);
        offset = WritePolygon(wkb, offset, minX, minY, centreX, maxY);
        WritePolygon(wkb, offset, centreX, minY, maxX, maxY);
        return wkb;
    }

    private static int WritePolygon(byte[] wkb, int offset, double minX, double minY, double maxX, double maxY)
    {
        offset = WriteHeader(wkb, offset, WkbPolygon, count: 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(offset), RingPointCount);
        offset += 4;
        ReadOnlySpan<double> ring = [minX, minY, maxX, minY, maxX, maxY, minX, maxY, minX, minY];
        foreach (var ordinate in ring)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(offset), ordinate);
            offset += sizeof(double);
        }

        return offset;
    }

    private static int WriteHeader(byte[] wkb, int offset, uint geometryType, uint count)
    {
        wkb[offset] = LittleEndianByteOrder;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(offset + 1), geometryType);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(offset + 5), count);
        return offset + 9;
    }
}
