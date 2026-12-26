// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Infrastructure.Services;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Tests.ParquetUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;

namespace Honua.Server.Tests.Features.Export.Writers;

// Writes the files that scripts/ci/verify-geoparquet-export-interop.py opens in GDAL, DuckDB, PyArrow
// and GeoPandas when HONUA_GEOPARQUET_INTEROP_DIR is set, and re-imports each one here.
[Protocol(TestProtocols.TestQuality)]
public sealed partial class GeoParquetExportInteropTests
{
    private const short GeospatialStatisticsField = 17;
    private const long OgcPointType = 1;
    private const long OgcPolygonType = 3;

    private static readonly (string Name, double Lon, double Lat, double X, double Y)[] Places =
    [
        ("San Francisco", -122.4194, 37.7749, -13627665.27, 4547675.35),
        ("New York", -73.9857, 40.7484, -8236045.11, 4975296.14),
        ("Sydney", 151.2093, -33.8688, 16832706.03, -4011373.12),
    ];

    [UnitTheory]
    [InlineData(GeoParquetOutputVersion.V2_0, 4326)]
    [InlineData(GeoParquetOutputVersion.V2_0, 3857)]
    [InlineData(GeoParquetOutputVersion.V1_1, 4326)]
    [InlineData(GeoParquetOutputVersion.V1_1, 3857)]
    [Operation(Operations.Export)]
    public async Task Export_ReimportsWithTheSameFeaturesCrsAndGeometryColumn(GeoParquetOutputVersion version, int srid)
    {
        var retainedRoot = Environment.GetEnvironmentVariable("HONUA_GEOPARQUET_INTEROP_DIR");
        var directory = retainedRoot ?? Path.Join(Path.GetTempPath(), $"honua-geoparquet-interop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, $"honua-{(version == GeoParquetOutputVersion.V2_0 ? "2.0" : "1.1")}-{srid}.parquet");
        try
        {
            var written = await GeoParquetExportWriter.WriteAsync(path, Rows(srid), Request(version, srid), CancellationToken.None);
            written.Should().Be(Places.Length);

            await using var stream = File.OpenRead(path);
            AssertGeometryColumnType(ParquetGeospatialSchemaReader.Read(stream), version, srid);
            AssertEmbeddedArrowGeometryField(stream, version, srid);

            var metadata = await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
            metadata.Srid.Should().Be(srid);
            metadata.Crs84Implied.Should().Be(srid == 4326);
            metadata.UnsupportedReason.Should().BeNull();

            var imported = new Dictionary<string, (double X, double Y)>();
            await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
            {
                imported.Add((string)feature.Attributes["name"], (feature.Geometry.Coordinate.X, feature.Geometry.Coordinate.Y));
            }

            imported.Should().Equal(Places.ToDictionary(
                place => place.Name,
                place => srid == 4326 ? (place.Lon, place.Lat) : (place.X, place.Y)));
        }
        finally
        {
            if (retainedRoot is null)
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Export_NotNullableFieldWithMissingNullOrNaN_ExportsAsNullableWithoutFailing()
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-geoparquet-nullable-{Guid.NewGuid():N}.parquet");
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false).Write(new Point(1, 2));
        var request = Request(GeoParquetOutputVersion.V2_0, 4326) with
        {
            Fields = [new ExportField("objectid", ExportFieldType.BigInteger, false), new ExportField("height_m", ExportFieldType.Double, false)]
        };
        try
        {
            var written = await GeoParquetExportWriter.WriteAsync(path, NullableRows(wkb), request, CancellationToken.None);
            written.Should().Be(4);
            await using var stream = File.OpenRead(path);
            using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
            reader.Schema.GetFieldByName("height_m").IsNullable.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        static async IAsyncEnumerable<Feature> NullableRows(byte[] geometry)
        {
            yield return Feature.Create(1, geometry, ImmutableDictionary<string, object?>.Empty);
            yield return Feature.Create(2, geometry, ImmutableDictionary<string, object?>.Empty.Add("height_m", null));
            yield return Feature.Create(3, geometry, ImmutableDictionary<string, object?>.Empty.Add("height_m", double.NaN));
            yield return Feature.Create(4, geometry, ImmutableDictionary<string, object?>.Empty.Add("height_m", 42.5));
            await Task.CompletedTask;
        }
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Export_WithNoRows_StillDeclaresTheNativeGeometryColumn()
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-geoparquet-empty-{Guid.NewGuid():N}.parquet");
        try
        {
            var written = await GeoParquetExportWriter.WriteAsync(
                path, AsyncEnumerable.Empty<Feature>(), Request(GeoParquetOutputVersion.V2_0, 3857), CancellationToken.None);
            written.Should().Be(0);

            await using var stream = File.OpenRead(path);
            AssertGeometryColumnType(ParquetGeospatialSchemaReader.Read(stream), GeoParquetOutputVersion.V2_0, 3857);
            AssertEmbeddedArrowGeometryField(stream, GeoParquetOutputVersion.V2_0, 3857);
            (await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None)).Srid.Should().Be(3857);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(2)]
    [Operation(Operations.Export)]
    public async Task Export_V2_StatesEachRowGroupsBoundingBoxAndGeometryTypes(int maxRowsPerBatch)
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-geoparquet-statistics-{Guid.NewGuid():N}.parquet");
        var square = new Polygon(new LinearRing([new(10, 20), new(30, 20), new(30, 50), new(10, 50), new(10, 20)]));
        var request = Request(GeoParquetOutputVersion.V2_0, 3857) with
        {
            GeometryType = ExportGeometryType.Mixed,
            Limits = new LimitsOptions { GeoParquet = new GeoParquetLimits { MaxRowsPerBatch = maxRowsPerBatch, RowsPerRowGroup = 2 } },
        };
        try
        {
            var written = await GeoParquetExportWriter.WriteAsync(
                path, Features(new Point(-5, 7), new Point(3, -2), square), request, CancellationToken.None);
            written.Should().Be(3);

            await using var stream = File.OpenRead(path);
            var (footer, _) = ParquetFooter.Read(stream);
            var statistics = ParquetFooter.RowGroups(footer)
                .Select(rowGroup => ParquetFooter.ColumnMetadata(rowGroup, "geometry").StructField(GeospatialStatisticsField))
                .ToList();
            statistics.Should().HaveCount(2);
            AssertGeospatialStatistics(statistics[0], (-5, 3, -2, 7), OgcPointType);
            AssertGeospatialStatistics(statistics[1], (10, 30, 20, 50), OgcPolygonType);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnitTheory]
    [InlineData("geoparquet", GeoParquetOutputVersion.V2_0)]
    [InlineData("parquet", GeoParquetOutputVersion.V2_0)]
    [InlineData("geoparquet-1.1", GeoParquetOutputVersion.V1_1)]
    [InlineData("GeoParquet-1.1", GeoParquetOutputVersion.V1_1)]
    [Operation(Operations.Export)]
    public void BuiltInExportFormats_GeoParquetTokens_SelectTheOutputVersion(string token, GeoParquetOutputVersion expected)
    {
        BuiltInExportFormats.Resolve(token).Should().Be(BuiltInExportFormat.GeoParquet);
        BuiltInExportFormats.GeoParquetVersion(token).Should().Be(expected);
    }

    private static void AssertGeometryColumnType(
        IReadOnlyList<ParquetGeospatialColumn> nativeColumns, GeoParquetOutputVersion version, int srid)
    {
        if (version == GeoParquetOutputVersion.V1_1)
        {
            nativeColumns.Should().BeEmpty();
            return;
        }

        var column = nativeColumns.Should().ContainSingle().Subject;
        column.Name.Should().Be("geometry");
        column.Kind.Should().Be(ParquetGeospatialKind.Geometry);
        column.PhysicalType.Should().Be(ParquetGeospatialSchemaReader.ByteArrayPhysicalType);
        if (srid == 4326)
        {
            column.Crs.Should().BeNull("an omitted Parquet crs is the OGC:CRS84 default");
        }
        else
        {
            GeoParquetCrsResolver.ResolveParquetCrs(column.Crs, fileMetadata: null).Srid.Should().Be(srid);
        }
    }

    // Arrow readers take the column type from the Arrow schema embedded in the footer, so a 2.0
    // geometry field must declare geoarrow.wkb there with the column's CRS.
    private static void AssertEmbeddedArrowGeometryField(Stream stream, GeoParquetOutputVersion version, int srid)
    {
        stream.Position = 0;
        using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
        var metadata = reader.Schema.GetFieldByName("geometry").Metadata ?? new Dictionary<string, string>();
        stream.Position = 0;
        if (version == GeoParquetOutputVersion.V1_1)
        {
            metadata.Should().NotContainKey("ARROW:extension:name");
            return;
        }

        metadata.Should().Contain("ARROW:extension:name", "geoarrow.wkb");
        using var extension = JsonDocument.Parse(metadata["ARROW:extension:metadata"]);
        var crs = extension.RootElement.GetProperty("crs");
        if (srid == 4326)
        {
            crs.GetString().Should().Be("OGC:CRS84");
            extension.RootElement.GetProperty("crs_type").GetString().Should().Be("authority_code");
        }
        else
        {
            crs.GetProperty("id").GetProperty("code").GetInt32().Should().Be(srid);
            extension.RootElement.GetProperty("crs_type").GetString().Should().Be("projjson");
        }
    }

    private static void AssertGeospatialStatistics(
        ThriftCompactStruct statistics, (double XMin, double XMax, double YMin, double YMax) box, long geometryType)
    {
        var boundingBox = statistics.StructField(1);
        (boundingBox.DoubleField(1), boundingBox.DoubleField(2), boundingBox.DoubleField(3), boundingBox.DoubleField(4))
            .Should().Be((box.XMin, box.XMax, box.YMin, box.YMax));
        statistics.ListField(2).Should().Equal(geometryType);
    }

    private static async IAsyncEnumerable<Feature> Features(params Geometry[] geometries)
    {
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false);
        for (var index = 0; index < geometries.Length; index++)
        {
            yield return Feature.Create(index + 1, writer.Write(geometries[index]),
                ImmutableDictionary<string, object?>.Empty.Add("name", $"feature {index + 1}"));
        }

        await Task.CompletedTask;
    }

    private static GeoParquetExportRequest Request(GeoParquetOutputVersion version, int srid) => new()
    {
        LayerName = "places",
        Fields = [new ExportField("objectid", ExportFieldType.BigInteger, false), new ExportField("name", ExportFieldType.String, true)],
        GeometryType = ExportGeometryType.Point,
        OutputSrid = srid,
        Limits = new LimitsOptions { GeoParquet = new GeoParquetLimits { MaxRowsPerBatch = 2, RowsPerRowGroup = 2 } },
        Logger = NullLogger.Instance,
        Target = GeoParquetExportTarget.StoredArtifact,
        Version = version
    };

    private static async IAsyncEnumerable<Feature> Rows(int srid)
    {
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false);
        for (var index = 0; index < Places.Length; index++)
        {
            var place = Places[index];
            var point = srid == 4326 ? new Point(place.Lon, place.Lat) : new Point(place.X, place.Y);
            yield return Feature.Create(index + 1, writer.Write(point), ImmutableDictionary<string, object?>.Empty.Add("name", place.Name));
        }

        await Task.CompletedTask;
    }
}
