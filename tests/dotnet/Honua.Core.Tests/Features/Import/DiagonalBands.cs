// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Tests.Features.Import;

// Parallel diagonal bands, each with one hole. The bands do not touch, but the envelope of each overlaps those of
// most others, so only the shapes tell which band a hole lies in.
internal static class DiagonalBands
{
    private const int PointsPerSide = 45;
    private const int Step = 2_000;
    private const int BandSpacing = 20;

    public static string GeoServicesJson(int bands, int rows)
    {
        var rings = Rings(bands).Select(ring => "[" + string.Join(',', ring.Select(point => string.Create(CultureInfo.InvariantCulture, $"[{point.X},{point.Y}]"))) + "]");
        var feature = $$$"""{"attributes":{},"geometry":{"rings":[{{{string.Join(',', rings)}}}]}}""";
        return $$"""{"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":3857},"features":[{{string.Join(',', Enumerable.Repeat(feature, rows))}}]}""";
    }

    public static byte[] GeodatabaseBlob(int bands)
    {
        const int polygonShape = 5;
        const int envelopeValues = 4;
        var rings = Rings(bands).ToList();
        using var blob = new MemoryStream();
        WriteUnsigned(blob, polygonShape);
        WriteUnsigned(blob, (ulong)rings.Sum(ring => ring.Length));
        WriteUnsigned(blob, (ulong)rings.Count);
        for (var value = 0; value < envelopeValues; value++)
        {
            WriteUnsigned(blob, 0);
        }

        rings.SkipLast(1).ToList().ForEach(ring => WriteUnsigned(blob, (ulong)ring.Length));
        var previous = (X: 0, Y: 0);
        foreach (var point in rings.SelectMany(ring => ring))
        {
            WriteSigned(blob, point.X - previous.X);
            WriteSigned(blob, point.Y - previous.Y);
            previous = point;
        }

        return blob.ToArray();
    }

    public static void AssertEachBandHasItsHole(NtsGeometry? geometry, int bands)
    {
        var polygons = geometry.Should().BeOfType<MultiPolygon>().Subject.Geometries.Cast<Polygon>().ToList();
        polygons.Should().HaveCount(bands).And.OnlyContain(polygon => polygon.NumInteriorRings == 1);
        polygons.Should().OnlyContain(polygon => polygon.IsValid);
    }

    // The clockwise shells first, then the counter-clockwise holes in the opposite order.
    private static IEnumerable<(int X, int Y)[]> Rings(int bands)
        => Enumerable.Range(0, bands).Select(band => Band(band * BandSpacing, height: 12).Reverse().ToArray())
            .Concat(Enumerable.Range(0, bands).Reverse().Select(band => Band((band * BandSpacing) + 4, height: 4)));

    private static (int X, int Y)[] Band(int offset, int height)
    {
        var inset = height == 4 ? 10 : 0;
        var bottom = Enumerable.Range(0, PointsPerSide).Select(index => (X: (index * Step) + inset, Y: (index * Step) + inset + offset)).ToList();
        if (inset > 0)
        {
            bottom.RemoveAt(bottom.Count - 1);
        }

        var ring = bottom.Concat(Enumerable.Reverse(bottom).Select(point => (point.X, Y: point.Y + height))).ToList();
        ring.Add(ring[0]);
        return [.. ring];
    }

    private static void WriteSigned(Stream blob, long value)
    {
        const int payloadBits = 6;
        var magnitude = (ulong)Math.Abs(value);
        var first = (byte)((magnitude & 0x3f) | (value < 0 ? 0x40u : 0u) | (magnitude >> payloadBits != 0 ? 0x80u : 0u));
        blob.WriteByte(first);
        if (magnitude >> payloadBits != 0)
        {
            WriteUnsigned(blob, magnitude >> payloadBits);
        }
    }

    private static void WriteUnsigned(Stream blob, ulong value)
    {
        for (; value >= 0x80; value >>= 7)
        {
            blob.WriteByte((byte)(value | 0x80));
        }

        blob.WriteByte((byte)value);
    }
}
