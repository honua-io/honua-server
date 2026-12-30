// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

// Reads polygon rings through the readers of the formats that mark a ring's role by its direction only.
internal static class RingFormatFiles
{
    private const uint PolygonType = 5;
    private const double OrdinateScale = 1e9;

    public static async Task<IReadOnlyList<(string Format, IFeature Feature)>> ReadInEachFormatAsync((double X, double Y)[][] rings)
        => [("FileGDB", ReadFileGdb(rings)), ("GeoServices JSON", await ReadGeoServicesJsonAsync(rings))];

    private static Feature ReadFileGdb((double X, double Y)[][] rings)
    {
        var reader = new GdbGeometryReader(new GeometryFactory(), new GdbGeometryDef { XYScale = OrdinateScale, ZScale = 1, MScale = 1 })
        {
            SourceSrid = 4326
        };
        var geometry = reader.ReadGeometry(FileGdbBlob(rings))!;
        geometry.SRID = 4326;
        return new Feature(geometry, new AttributesTable());
    }

    private static async Task<IFeature> ReadGeoServicesJsonAsync((double X, double Y)[][] rings)
    {
        var json = JsonSerializer.Serialize(new
        {
            spatialReference = new { wkid = 4326 },
            features = new[] { new { geometry = new { rings = rings.Select(ring => ring.Select(point => new[] { point.X, point.Y })) } } }
        });
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await GeoServicesJsonFormatReader.ReadStreamingAsync(stream, CancellationToken.None).SingleAsync();
    }

    // Type, point count, part count, envelope, the size of each part but the last, then the ordinates as differences.
    private static byte[] FileGdbBlob((double X, double Y)[][] rings)
    {
        var blob = new List<byte>();
        WriteUnsigned(blob, PolygonType);
        WriteUnsigned(blob, (ulong)rings.Sum(ring => ring.Length));
        WriteUnsigned(blob, (ulong)rings.Length);
        blob.AddRange(new byte[4]);
        foreach (var ring in rings.SkipLast(1))
        {
            WriteUnsigned(blob, (ulong)ring.Length);
        }

        var (previousX, previousY) = (0L, 0L);
        foreach (var point in rings.SelectMany(ring => ring))
        {
            var (x, y) = ((long)Math.Round(point.X * OrdinateScale), (long)Math.Round(point.Y * OrdinateScale));
            WriteSigned(blob, x - previousX);
            WriteSigned(blob, y - previousY);
            (previousX, previousY) = (x, y);
        }

        return [.. blob];
    }

    private static void WriteUnsigned(List<byte> blob, ulong value)
    {
        for (; value >= 0x80; value >>= 7)
        {
            blob.Add((byte)(value | 0x80));
        }

        blob.Add((byte)value);
    }

    // The first byte holds the sign and the six lowest bits.
    private static void WriteSigned(List<byte> blob, long value)
    {
        var magnitude = (ulong)Math.Abs(value);
        var first = (byte)((magnitude & 0x3f) | (value < 0 ? 0x40u : 0u));
        if (magnitude <= 0x3f)
        {
            blob.Add(first);
            return;
        }

        blob.Add((byte)(first | 0x80));
        WriteUnsigned(blob, magnitude >> 6);
    }
}
