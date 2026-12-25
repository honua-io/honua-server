// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Tests.Features.Import;

// Writes the bands of DiagonalBandRings in the formats the import readers accept.
internal static class DiagonalBands
{
    public static string GeoServicesJson(int bands, int rows)
    {
        var rings = DiagonalBandRings.Create(bands).Select(ring => "[" + string.Join(',', ring.Select(point => string.Create(CultureInfo.InvariantCulture, $"[{point.X},{point.Y}]"))) + "]");
        var feature = $$$"""{"attributes":{},"geometry":{"rings":[{{{string.Join(',', rings)}}}]}}""";
        return $$"""{"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":3857},"features":[{{string.Join(',', Enumerable.Repeat(feature, rows))}}]}""";
    }

    public static byte[] GeodatabaseBlob(int bands)
    {
        const int polygonShape = 5;
        const int envelopeValues = 4;
        var rings = DiagonalBandRings.Create(bands).ToList();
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
