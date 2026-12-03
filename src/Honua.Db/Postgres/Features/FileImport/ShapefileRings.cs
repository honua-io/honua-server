// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.Features.FileImport;

// Reads a polygon record's rings straight from the .shp bytes, closing any ring written open. The shapefile
// library replaces an open or short ring with a placeholder, so repair works from these rings instead.
internal static class ShapefileRings
{
    private const int RecordHeadLength = 44;
    private const int PartCountOffset = 36;
    private const int PointCountOffset = 40;
    private const int ZRangeLength = 16;
    private const int PolygonZ = 15;

    // The first point index of each part, or null when they do not start at 0 and rise within the point count.
    public static int[]? ReadPartStarts(Stream shp, int partCount, int pointCount)
    {
        var starts = new int[partCount];
        Span<byte> value = stackalloc byte[sizeof(int)];
        for (var part = 0; part < partCount; part++)
        {
            shp.ReadExactly(value);
            starts[part] = BinaryPrimitives.ReadInt32LittleEndian(value);
            var previous = part == 0 ? 0 : starts[part - 1];
            if (starts[part] < previous || starts[part] > pointCount || (part == 0 && starts[part] != 0))
            {
                return null;
            }
        }

        return starts;
    }

    public static IReadOnlyList<Coordinate[]> Read(string shpPath, long contentOffset)
    {
        using var shp = new FileStream(shpPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
        shp.Position = contentOffset;
        var head = new byte[RecordHeadLength];
        shp.ReadExactly(head);
        var shapeType = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (shapeType is not (5 or PolygonZ or 25))
        {
            return [];
        }

        var pointCount = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(PointCountOffset));
        var starts = ReadPartStarts(shp, BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(PartCountOffset)), pointCount) ?? [];
        var points = ReadPoints(shp, pointCount);
        if (shapeType == PolygonZ)
        {
            ReadZ(shp, points);
        }

        return SplitRings(points, starts);
    }

    private static Coordinate[] ReadPoints(Stream shp, int pointCount)
    {
        var points = new Coordinate[pointCount];
        Span<byte> xy = stackalloc byte[2 * sizeof(double)];
        for (var index = 0; index < pointCount; index++)
        {
            shp.ReadExactly(xy);
            points[index] = new Coordinate(
                BinaryPrimitives.ReadDoubleLittleEndian(xy),
                BinaryPrimitives.ReadDoubleLittleEndian(xy[sizeof(double)..]));
        }

        return points;
    }

    private static void ReadZ(Stream shp, Coordinate[] points)
    {
        shp.Position += ZRangeLength;
        Span<byte> z = stackalloc byte[sizeof(double)];
        for (var index = 0; index < points.Length; index++)
        {
            shp.ReadExactly(z);
            points[index] = new CoordinateZ(points[index].X, points[index].Y, BinaryPrimitives.ReadDoubleLittleEndian(z));
        }
    }

    private static List<Coordinate[]> SplitRings(Coordinate[] points, int[] starts)
    {
        var rings = new List<Coordinate[]>(starts.Length);
        for (var part = 0; part < starts.Length; part++)
        {
            var end = part + 1 < starts.Length ? starts[part + 1] : points.Length;
            var ring = points[starts[part]..end];
            rings.Add(ring.Length >= 3 && !ring[0].Equals2D(ring[^1]) ? [.. ring, ring[0].Copy()] : ring);
        }

        return rings;
    }
}
