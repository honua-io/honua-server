// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Infrastructure.Services;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using StoredFeature = Honua.Core.Features.FeatureStore.Domain.Feature;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed class RoundTripFidelityRegressionTests
{
    [UnitTest]
    public async Task CsvFormatReader_CommaDelimitedRowWithSemicolonAndQuote_DoesNotSwallowNextRow()
    {
        var csv = "name,note,WKT\nfirst,a;\"b,POINT (1 2)\nsecond,\"ok\",POINT (3 4)\n";
        var rows = await ReadCsvAsync(Encoding.UTF8.GetBytes(csv));

        Assert.Equal(2, rows.Count);
        Assert.Equal("first", rows[0].Attributes["name"]);
        Assert.Equal("a;\"b", rows[0].Attributes["note"]);
        Assert.Equal(new Point(1, 2), rows[0].Geometry);
        Assert.Equal("second", rows[1].Attributes["name"]);
        Assert.Equal("ok", rows[1].Attributes["note"]);
        Assert.Equal(new Point(3, 4), rows[1].Geometry);
    }

    [UnitTest]
    public async Task CsvFormatReader_DeclaredSemicolonWithCommaAndQuoteInHeaderSample_KeepsAllRows()
    {
        var csv = "sep=;\nname;note;WKT\nfirst;a,\"b;POINT (1 2)\nsecond;\"ok\";POINT (3 4)\n";
        var rows = await ReadCsvAsync(Encoding.UTF8.GetBytes(csv));

        Assert.Equal(2, rows.Count);
        Assert.Equal("a,\"b", rows[0].Attributes["note"]);
        Assert.Equal(new Point(1, 2), rows[0].Geometry);
        Assert.Equal("second", rows[1].Attributes["name"]);
    }

    [UnitTest]
    public async Task CsvFormatReader_MultilineQuotedFieldWithSemicolons_DetectsCommaDelimiter()
    {
        var csv = "name,note;unit,WKT\nfirst,\"hello\nx;y\na;b\nc;d\nend\",POINT (1 2)\n";
        var rows = await ReadCsvAsync(Encoding.UTF8.GetBytes(csv));

        Assert.Single(rows);
        Assert.Equal("first", rows[0].Attributes["name"]);
        Assert.Equal("hello\nx;y\na;b\nc;d\nend", rows[0].Attributes["note;unit"]);
        Assert.Equal(new Point(1, 2), rows[0].Geometry);
    }

    [UnitTest]
    public async Task CsvFormatReader_TryDetectGeometrySrid_TruncatedQuotedField_ReturnsNull()
    {
        var csv = "name,note,WKT\nfirst,\"hello\nworld\nstill open";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var srid = await CsvFormatReader.TryDetectGeometrySridAsync(stream, CancellationToken.None);

        Assert.Null(srid);
    }

    [UnitTest]
    public async Task CsvExportWriter_FieldNamedWkt_ReservesUniqueGeometryHeaderForRoundTrip()
    {
        var point = new WKTReader().Read("POINT (10 20)");
        var feature = StoredFeature.Create(
            1,
            new WKBWriter().Write(point),
            ImmutableDictionary<string, object?>.Empty.Add("WKT", "user-text"));
        await using var output = new MemoryStream();
        await CsvExportWriter.WriteAsync(
            output,
            StreamOf(feature),
            [new ExportField("WKT", ExportFieldType.String, true)],
            CancellationToken.None);

        var header = Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF').Split('\n')[0].TrimEnd('\r');
        Assert.Equal("WKT,WKT_1", header);
        var row = Assert.Single(await ReadCsvAsync(output.ToArray()));
        Assert.Equal("user-text", row.Attributes["WKT"]);
        Assert.Equal("POINT (10 20)", row.Attributes["WKT_1"]);
    }

    [UnitTest]
    public async Task GeoPackageExportWriter_NanDoubleAndFloat_StoresNullWithoutCrashing()
    {
        var scratch = CreateTempDir("honua-gpkg-nan");
        try
        {
            var path = Path.Join(scratch, "nan.gpkg");
            var fields = new[]
            {
                new ExportField("d_nan", ExportFieldType.Double, true),
                new ExportField("f_nan", ExportFieldType.Float, true),
                new ExportField("d_ok", ExportFieldType.Double, true)
            };
            var feature = MakeFeature(1, "POINT (1 2)", ("d_nan", double.NaN), ("f_nan", float.NaN), ("d_ok", 1.5d));
            var result = await GeoPackageExportWriter.WriteAsync(
                path, StreamOf(feature), fields, ExportGeometryType.Point, 4326, "EPSG:4326", null, CancellationToken.None);

            Assert.Equal(1, result.WrittenCount);
            var row = Assert.Single(await ReadGeoPackageAsync(path));
            Assert.Null(row.Attributes["d_nan"]);
            Assert.Null(row.Attributes["f_nan"]);
            Assert.Equal(1.5d, row.Attributes["d_ok"]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(scratch, recursive: true);
        }
    }

    [UnitTest]
    public async Task GeoPackageExportWriter_EmptyGeometry_SetsEmptyGeometryHeaderFlag()
    {
        var scratch = CreateTempDir("honua-gpkg-empty");
        try
        {
            var path = Path.Join(scratch, "empty.gpkg");
            var empty = StoredFeature.Create(
                1,
                new WKBWriter().Write(new GeometryFactory().CreatePoint()),
                ImmutableDictionary<string, object?>.Empty);
            await GeoPackageExportWriter.WriteAsync(
                path, StreamOf(empty), [], ExportGeometryType.Point, 4326, "EPSG:4326", null, CancellationToken.None);

            var flag = await ReadFirstGpkgFlagAsync(path);
            Assert.Equal(0x11, flag);
            var row = Assert.Single(await ReadGeoPackageAsync(path));
            Assert.True(row.Geometry?.IsEmpty);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(scratch, recursive: true);
        }
    }

    [UnitTest]
    public async Task ShapefileExportWriter_EmojiFieldNameAtTruncationBoundary_DoesNotSplitSurrogateAndWarns()
    {
        var scratch = CreateTempDir("honua-shp-emoji");
        try
        {
            var field = new ExportField("field_123😀x", ExportFieldType.String, true);
            var (result, rows) = await ExportAndReadShapefileAsync(
                scratch,
                [field],
                [MakeFeature(1, "POINT (1 2)", (field.Name, "ok"))]);

            Assert.NotEmpty(result.Warnings);
            var row = Assert.Single(rows);
            Assert.Equal("ok", row.Attributes["field_123"]);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [UnitTest]
    public async Task ShapefileExportWriter_MultiByteFieldNameExceedingTenUtf8Bytes_FitsAndWarns()
    {
        var scratch = CreateTempDir("honua-shp-utf8");
        try
        {
            var field = new ExportField("straße_abc", ExportFieldType.String, true);
            var (result, rows) = await ExportAndReadShapefileAsync(
                scratch,
                [field],
                [MakeFeature(1, "POINT (1 2)", (field.Name, "ok"))]);

            Assert.Contains(result.Warnings, warning => warning.Contains("straße_abc", StringComparison.Ordinal));
            var row = Assert.Single(rows);
            Assert.Equal("ok", row.Attributes["straße_ab"]);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [UnitTest]
    public async Task GpxFormatReader_CdataAndCommentsInsideTextElements_PreservesFullText()
    {
        const string gpx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
              <wpt lat="21.3" lon="-157.8">
                <name>Rock &amp; Roll</name>
                <cmt>A<![CDATA[B]]>C</cmt>
                <desc>foo<!--comment-->bar</desc>
              </wpt>
              <rte>
                <name>A<![CDATA[B]]>C</name>
                <rtept lat="1" lon="2" />
                <rtept lat="3" lon="4" />
              </rte>
            </gpx>
            """;
        var rows = await ReadGpxAsync(gpx);

        Assert.Equal(2, rows.Count);
        Assert.Equal("Rock & Roll", rows[0].Attributes["name"]);
        Assert.Equal("ABC", rows[0].Attributes["cmt"]);
        Assert.Equal("foobar", rows[0].Attributes["desc"]);
        Assert.Equal("ABC", rows[1].Attributes["name"]);
    }

    [UnitTest]
    public async Task GeoParquetExportWriter_OutOfRangeEpochAndInvariantCulture_WritesNullAndPreservesFloat()
    {
        var scratch = CreateTempDir("honua-gpq-epoch");
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var path = Path.Join(scratch, "out.parquet");
            var request = new GeoParquetExportRequest
            {
                LayerName = "epoch-culture",
                Fields =
                [
                    new ExportField("flt", ExportFieldType.Float, true),
                    new ExportField("dt", ExportFieldType.DateTime, true)
                ],
                GeometryType = ExportGeometryType.Point,
                OutputSrid = 4326,
                Limits = new LimitsOptions(),
                Logger = NullLogger.Instance,
                Version = GeoParquetOutputVersion.V1_1
            };
            var feature = MakeFeature(1, "POINT (1 2)", ("flt", "1.5"), ("dt", long.MaxValue));
            await GeoParquetExportWriter.WriteAsync(path, StreamOf(feature), request, CancellationToken.None);

            await using var stream = File.OpenRead(path);
            var row = Assert.Single(await ReadGeoParquetAsync(stream));
            Assert.Equal(1.5f, row.Attributes["flt"]);
            Assert.Null(row.Attributes["dt"]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            Directory.Delete(scratch, recursive: true);
        }
    }

    [UnitTest]
    public void OgcCsvRowBuilder_NulCharacterAndGeometryCollection_SanitizesTextAndUsesGeometriesKey()
    {
        using var builder = new OgcCsvRowBuilder(["txt"], "id");
        var row = builder.BuildRow(new GeoJsonFeature
        {
            Id = 1,
            Properties = new Dictionary<string, object?> { ["txt"] = "a\0b" },
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "GeometryCollection",
                CoordinatesJson = "[{\"type\":\"Point\",\"coordinates\":[1,2]}]"
            }
        }).ToString();

        Assert.Equal(
            "1,a\uFFFDb,\"{\"\"type\"\":\"\"GeometryCollection\"\",\"\"geometries\"\":[{\"\"type\"\":\"\"Point\"\",\"\"coordinates\"\":[1,2]}]}\"",
            row);
    }

    private static async Task<(ShapefileWriteResult Result, List<IFeature> Rows)> ExportAndReadShapefileAsync(
        string scratch, ExportField[] fields, StoredFeature[] rows)
    {
        await using var output = new MemoryStream();
        var result = await ShapefileExportWriter.WriteAsync(
            output, StreamOf(rows), fields, ExportGeometryType.Point, null, NullLogger.Instance, CancellationToken.None);
        output.Position = 0;
        using var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
        zip.ExtractToDirectory(scratch);
        var shpPath = Path.Join(scratch, "export.shp");
        var encoding = await ShapefileTextEncoding.ResolveAsync(shpPath, CancellationToken.None);
        var readBack = new List<IFeature>();
        await foreach (var feature in ShapefileFeatureReader.ReadAsync(shpPath, encoding.Encoding, CancellationToken.None))
        {
            readBack.Add(feature);
        }

        return (result, readBack);
    }

    private static async Task<byte> ReadFirstGpkgFlagAsync(string path)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT geom FROM features ORDER BY fid LIMIT 1";
        var blob = (byte[])(await cmd.ExecuteScalarAsync())!;
        return blob[3];
    }

    private static async Task<List<IFeature>> ReadCsvAsync(byte[] bytes)
    {
        await using var stream = new MemoryStream(bytes);
        var rows = new List<IFeature>();
        await foreach (var feature in CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            rows.Add(feature);
        }

        return rows;
    }

    private static async Task<List<IFeature>> ReadGpxAsync(string gpx)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gpx));
        var rows = new List<IFeature>();
        await foreach (var feature in GpxFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            rows.Add(feature);
        }

        return rows;
    }

    private static async Task<List<IFeature>> ReadGeoPackageAsync(string path)
    {
        var method = typeof(StreamingFileImportService).GetMethod(
            "ReadGeoPackageStreamingAsync",
            BindingFlags.NonPublic | BindingFlags.Static,
            null,
            [typeof(string), typeof(string), typeof(CancellationToken)],
            null)!;
        var stream = (IAsyncEnumerable<IFeature>)method.Invoke(null, [path, null, CancellationToken.None])!;
        var features = new List<IFeature>();
        await foreach (var feature in stream)
        {
            features.Add(feature);
        }

        return features;
    }

    private static async Task<List<IFeature>> ReadGeoParquetAsync(Stream stream)
    {
        var features = new List<IFeature>();
        await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, ImportLimits.Default, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }

    private static StoredFeature MakeFeature(long id, string wkt, params (string Key, object? Value)[] attrs)
    {
        var geom = new WKTReader().Read(wkt);
        var coords = geom.Coordinates;
        var wkb = new WKBWriter(
            ByteOrder.LittleEndian,
            false,
            coords.Any(c => !double.IsNaN(c.Z)),
            coords.Any(c => !double.IsNaN(c.M))).Write(geom);
        return StoredFeature.Create(id, wkb, attrs.ToImmutableDictionary(a => a.Key, a => a.Value));
    }

    private static async IAsyncEnumerable<StoredFeature> StreamOf(params StoredFeature[] rows)
    {
        foreach (var row in rows)
        {
            yield return row;
        }

        await Task.CompletedTask;
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Join(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
