// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.MySql.Features.Infrastructure;

internal enum MySqlSpatialComparisonMode
{
    Native,
    Planar
}

internal readonly record struct PreparedMySqlGeometry(byte[] Wkb, BoundingBox? GeographicEnvelope)
{
    public MySqlSpatialComparisonMode ComparisonMode
        => GeographicEnvelope is null ? MySqlSpatialComparisonMode.Native : MySqlSpatialComparisonMode.Planar;

    public byte[] GeographicWkb
        => GeographicEnvelope is { } envelope ? MySqlGeographicEnvelope.SplitIfNeeded(Wkb, envelope) : Wkb;
}

// MySQL joins geographic polygon vertices by the shorter geodesic, so an envelope ring spanning
// more than 180 degrees of longitude selects the complementary longitudes instead (a world bbox
// matches nothing). Splitting it at its centre meridian keeps every piece at most 180 degrees wide.
// Planar relations take the undivided box: the edge the halves share would put features on the
// centre meridian on a boundary instead of in the interior.
internal static class MySqlGeographicEnvelope
{
    private const double MaxUnambiguousLongitudeSpan = 180.0;
    private const byte BigEndian = 0;
    private const byte LittleEndian = 1;
    private const uint WkbPolygon = 3;
    private const int EnvelopePolygonWkbLength = 1 + 4 + 4 + 4 + (5 * 2 * sizeof(double));

    public static bool IsGeographicOnMySql(int srid, MySqlEngineFlavor engineFlavor)
        => engineFlavor == MySqlEngineFlavor.Mysql
            && GeographicSridClassifier.IsGeographicSrid(srid);

    public static bool NeedsSplit(BoundingBox envelope)
        => envelope.MaxX - envelope.MinX > MaxUnambiguousLongitudeSpan;

    public static byte[] SplitAtCentreMeridian(BoundingBox envelope)
    {
        var centreX = envelope.MinX + ((envelope.MaxX - envelope.MinX) / 2);
        return EnvelopeWkb.MultiPolygon(envelope with { MaxX = centreX }, envelope with { MinX = centreX });
    }

    public static byte[] SplitIfNeeded(byte[] plainWkb, BoundingBox envelope)
        => NeedsSplit(envelope) ? SplitAtCentreMeridian(envelope) : plainWkb;

    public static PreparedMySqlGeometry PrepareWkb(byte[] wkb, int srid, MySqlEngineFlavor engineFlavor)
    {
        var plainWkb = WkbSridNormalizer.RemoveEmbeddedSrid(wkb);
        var geographicEnvelope = IsGeographicOnMySql(srid, engineFlavor) ? TryExtractAxisAlignedEnvelope(plainWkb) : null;
        return new PreparedMySqlGeometry(plainWkb, geographicEnvelope);
    }

    public static BoundingBox? TryExtractAxisAlignedEnvelope(ReadOnlySpan<byte> plainWkb)
    {
        if (plainWkb.Length != EnvelopePolygonWkbLength || plainWkb[0] is not (BigEndian or LittleEndian))
        {
            return null;
        }

        var byteOrder = plainWkb[0];
        if (ReadUInt32(plainWkb.Slice(1, 4), byteOrder) != WkbPolygon
            || ReadUInt32(plainWkb.Slice(5, 4), byteOrder) != 1u
            || ReadUInt32(plainWkb.Slice(9, 4), byteOrder) != 5u)
        {
            return null;
        }

        Span<double> xs = stackalloc double[5];
        Span<double> ys = stackalloc double[5];
        var offset = 13;
        for (var i = 0; i < 5; i++)
        {
            var x = ReadDouble(plainWkb.Slice(offset, 8), byteOrder);
            var y = ReadDouble(plainWkb.Slice(offset + 8, 8), byteOrder);
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                return null;
            }

            xs[i] = x;
            ys[i] = y;
            offset += 16;
        }

        return TryBuildAxisAlignedBox(xs, ys);
    }

    private static BoundingBox? TryBuildAxisAlignedBox(ReadOnlySpan<double> xs, ReadOnlySpan<double> ys)
    {
        if (!IsSameOrdinate(xs[0], xs[4]) || !IsSameOrdinate(ys[0], ys[4]))
        {
            return null;
        }

        var minX = Math.Min(Math.Min(xs[0], xs[1]), Math.Min(xs[2], xs[3]));
        var maxX = Math.Max(Math.Max(xs[0], xs[1]), Math.Max(xs[2], xs[3]));
        var minY = Math.Min(Math.Min(ys[0], ys[1]), Math.Min(ys[2], ys[3]));
        var maxY = Math.Max(Math.Max(ys[0], ys[1]), Math.Max(ys[2], ys[3]));
        if (minX >= maxX || minY >= maxY)
        {
            return null;
        }

        var cornerMask = 0;
        for (var i = 0; i < 4; i++)
        {
            var atMinX = IsSameOrdinate(xs[i], minX);
            var atMaxX = IsSameOrdinate(xs[i], maxX);
            var atMinY = IsSameOrdinate(ys[i], minY);
            var atMaxY = IsSameOrdinate(ys[i], maxY);
            var edgeAxisAligned = IsSameOrdinate(xs[i], xs[i + 1]) ^ IsSameOrdinate(ys[i], ys[i + 1]);
            if ((!atMinX && !atMaxX) || (!atMinY && !atMaxY) || !edgeAxisAligned)
            {
                return null;
            }

            var cornerBit = (atMaxX ? 1 : 0) | (atMaxY ? 2 : 0);
            cornerMask |= 1 << cornerBit;
        }

        return cornerMask == 0b1111 ? BoundingBox.Create(minX, minY, maxX, maxY) : null;
    }

    private static bool IsSameOrdinate(double first, double second)
        => first.CompareTo(second) == 0;

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, byte byteOrder)
        => byteOrder == LittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt32BigEndian(bytes);

    private static double ReadDouble(ReadOnlySpan<byte> bytes, byte byteOrder)
        => byteOrder == LittleEndian
            ? BinaryPrimitives.ReadDoubleLittleEndian(bytes)
            : BinaryPrimitives.ReadDoubleBigEndian(bytes);
}
