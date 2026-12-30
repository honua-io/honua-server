// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

// Writes shapefiles byte by byte so tests can produce the damaged headers and records real tools never write.
internal sealed class ShapefileTestFiles
{
    private const string Wgs84Prj = "GEOGCS[\"GCS_WGS_1984\",DATUM[\"D_WGS_1984\",SPHEROID[\"WGS_1984\",6378137.0,298.257223563]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]]";

    public int ShapeType { get; init; } = 1;

    public List<byte[]> Shapes { get; } = [];

    public List<(string Name, char Type, int Length, int Decimals)> Fields { get; init; } = [("NAME", 'C', 40, 0)];

    public List<string[]> Rows { get; } = [];

    public static ShapefileTestFiles Points(int count)
    {
        var files = new ShapefileTestFiles();
        for (var i = 0; i < count; i++)
        {
            files.Shapes.Add(PointRecord(-157.8 - (i * 0.001), 21.3 + (i * 0.001)));
            files.Rows.Add([$"Name{i:D4}"]);
        }

        return files;
    }

    public static byte[] PointRecord(double x, double y)
    {
        var record = new byte[20];
        BinaryPrimitives.WriteInt32LittleEndian(record, 1);
        BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(4), x);
        BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(12), y);
        return record;
    }

    public static byte[] PolygonRecord(params (double X, double Y)[][] rings)
    {
        var points = rings.SelectMany(ring => ring).ToArray();
        var record = new byte[44 + (4 * rings.Length) + (16 * points.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(record, 5);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(36), rings.Length);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(40), points.Length);
        var offset = 44;
        var start = 0;
        foreach (var ring in rings)
        {
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(offset), start);
            offset += 4;
            start += ring.Length;
        }

        foreach (var (x, y) in points)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(offset), x);
            BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(offset + 8), y);
            offset += 16;
        }

        return record;
    }

    public static byte[] MeasuredPolygonRecord((double X, double Y)[] ring, double[] measures)
    {
        var polygon = PolygonRecord(ring);
        var record = new byte[polygon.Length + 16 + (8 * measures.Length)];
        polygon.CopyTo(record, 0);
        BinaryPrimitives.WriteInt32LittleEndian(record, 25);
        BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(polygon.Length), measures.Min());
        BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(polygon.Length + 8), measures.Max());
        for (var index = 0; index < measures.Length; index++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(record.AsSpan(polygon.Length + 16 + (8 * index)), measures[index]);
        }

        return record;
    }

    public Dictionary<string, byte[]> Build() => new()
    {
        [".shp"] = ShpFile(),
        [".shx"] = ShxFile(),
        [".dbf"] = Dbf(),
        [".prj"] = Encoding.ASCII.GetBytes(Wgs84Prj)
    };

    public static MemoryStream Zip(Dictionary<string, byte[]> files)
    {
        var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (extension, bytes) in files)
            {
                using var entry = archive.CreateEntry("data" + extension).Open();
                entry.Write(bytes);
            }
        }

        zip.Position = 0;
        return zip;
    }

    public static string WriteToDirectory(Dictionary<string, byte[]> files)
    {
        var directory = Directory.CreateTempSubdirectory("honua-shp-test-").FullName;
        foreach (var (extension, bytes) in files)
        {
            File.WriteAllBytes(Path.Join(directory, "data" + extension), bytes);
        }

        return Path.Join(directory, "data.shp");
    }

    public async Task<List<IFeature>> ReadFeaturesAsync(int? sourceSrid = null)
    {
        var shpPath = WriteToDirectory(Build());
        try
        {
            var features = new List<IFeature>();
            var source = new ShapefileSource(shpPath, Encoding.UTF8, ImportLimits.Default) { SourceSrid = sourceSrid };
            await foreach (var feature in ShapefileFeatureReader.ReadAsync(source, CancellationToken.None))
            {
                features.Add(feature);
            }

            return features;
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(shpPath)!, recursive: true);
        }
    }

    private byte[] ShpFile()
    {
        using var file = new MemoryStream();
        file.Write(MainHeader(100 + Shapes.Sum(shape => 8 + shape.Length)));
        for (var i = 0; i < Shapes.Count; i++)
        {
            file.Write(RecordEntry(i + 1, Shapes[i].Length));
            file.Write(Shapes[i]);
        }

        return file.ToArray();
    }

    private byte[] ShxFile()
    {
        using var file = new MemoryStream();
        file.Write(MainHeader(100 + (8 * Shapes.Count)));
        var offset = 100;
        foreach (var shape in Shapes)
        {
            file.Write(RecordEntry(offset / 2, shape.Length));
            offset += 8 + shape.Length;
        }

        return file.ToArray();
    }

    private static byte[] RecordEntry(int first, int contentLength)
    {
        var entry = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(entry, first);
        BinaryPrimitives.WriteInt32BigEndian(entry.AsSpan(4), contentLength / 2);
        return entry;
    }

    private byte[] MainHeader(int fileLength)
    {
        var header = new byte[100];
        BinaryPrimitives.WriteInt32BigEndian(header, 9994);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(24), fileLength / 2);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(32), ShapeType);
        return header;
    }

    private byte[] Dbf()
    {
        using var dbf = new MemoryStream();
        var header = new byte[32];
        header[0] = 0x03;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), Rows.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), (ushort)(33 + (32 * Fields.Count)));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), (ushort)(1 + Fields.Sum(field => field.Length)));
        dbf.Write(header);
        foreach (var (name, type, length, decimals) in Fields)
        {
            var descriptor = new byte[32];
            Encoding.ASCII.GetBytes(name).CopyTo(descriptor, 0);
            descriptor[11] = (byte)type;
            descriptor[16] = (byte)length;
            descriptor[17] = (byte)decimals;
            dbf.Write(descriptor);
        }

        dbf.WriteByte(0x0D);
        foreach (var row in Rows)
        {
            dbf.WriteByte((byte)' ');
            for (var i = 0; i < Fields.Count; i++)
            {
                var text = i < row.Length ? row[i] : string.Empty;
                var cell = Fields[i].Type is 'N' or 'F' ? text.PadLeft(Fields[i].Length) : text.PadRight(Fields[i].Length);
                dbf.Write(Encoding.ASCII.GetBytes(cell));
            }
        }

        dbf.WriteByte(0x1A);
        return dbf.ToArray();
    }
}
