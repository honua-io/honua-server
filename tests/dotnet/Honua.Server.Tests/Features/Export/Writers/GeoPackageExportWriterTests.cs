// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;
using WkbWriter = NetTopologySuite.IO.WKBWriter;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed class GeoPackageExportWriterTests
{
    [Fact]
    public async Task WriteAsync_WithPolygonLayer_WritesConformantGeoPackageMetadata()
    {
        var tempPath = CreateTempGeoPackagePath();

        try
        {
            await GeoPackageExportWriter.WriteAsync(
                tempPath,
                AsAsyncEnumerable(CreateFeature(1, CreatePolygonWkb())),
                [],
                ExportGeometryType.Polygon,
                4326,
                "EPSG:4326",
                null,
                CancellationToken.None);

            var metadata = await ReadGeoPackageMetadataAsync(tempPath);
            metadata.DataTypeDefault.Should().BeNull();
            metadata.GeometryColumnType.Should().Be("POLYGON");
            metadata.GeometryTypeName.Should().Be("POLYGON");
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task WriteAsync_WithZmGeometry_RegistersMandatoryZAndMMetadata()
    {
        var tempPath = CreateTempGeoPackagePath();

        try
        {
            await GeoPackageExportWriter.WriteAsync(
                tempPath,
                AsAsyncEnumerable(CreateFeature(1, CreatePointWkbWithZm(10, 20, 30, 40))),
                [],
                ExportGeometryType.Point,
                4326,
                "EPSG:4326",
                null,
                CancellationToken.None);

            var dimensions = await ReadGeometryDimensionsAsync(tempPath);
            dimensions.Z.Should().Be(1);
            dimensions.M.Should().Be(1);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task WriteAsync_WithMixedZGeometry_RegistersOptionalZMetadata()
    {
        var tempPath = CreateTempGeoPackagePath();

        try
        {
            await GeoPackageExportWriter.WriteAsync(
                tempPath,
                AsAsyncEnumerable(
                    CreateFeature(1, CreatePointWkb(10, 20)),
                    CreateFeature(2, CreatePointWkbWithZ(30, 40, 50))),
                [],
                ExportGeometryType.Point,
                4326,
                "EPSG:4326",
                null,
                CancellationToken.None);

            var dimensions = await ReadGeometryDimensionsAsync(tempPath);
            dimensions.Z.Should().Be(2);
            dimensions.M.Should().Be(0);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [UnitTest]
    public async Task WriteAsync_WithEmbeddedEwkbSrid_StripsEwkbSridFromInnerWkbPayload()
    {
        var tempPath = CreateTempGeoPackagePath();

        try
        {
            var ewkbPoint = new WkbWriter(NetTopologySuite.IO.ByteOrder.LittleEndian, handleSRID: true, emitZ: true, emitM: false)
                .Write(new Point(new CoordinateZ(10, 20, 30)) { SRID = 4326 });

            await GeoPackageExportWriter.WriteAsync(
                tempPath,
                AsAsyncEnumerable(CreateFeature(1, ewkbPoint)),
                [],
                ExportGeometryType.Point,
                4326,
                "EPSG:4326",
                null,
                CancellationToken.None);

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT geom FROM features LIMIT 1";
            var blob = (byte[])(await cmd.ExecuteScalarAsync())!;

            // 8-byte GeoPackage header + inner WKB without 4-byte embedded EWKB SRID
            blob.Length.Should().Be(8 + ewkbPoint.Length - 4);
            var innerWkb = blob.AsSpan(8).ToArray();
            var innerType = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(innerWkb.AsSpan(1, 4));
            (innerType & 0x20000000u).Should().Be(0u, "inner WKB payload must not retain the EWKB SRID flag");
            var parsed = new NetTopologySuite.IO.WKBReader().Read(innerWkb);
            parsed.Coordinate.X.Should().Be(10);
            parsed.Coordinate.Y.Should().Be(20);
            parsed.Coordinate.Z.Should().Be(30);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [UnitTest]
    public async Task WriteAsync_DatesOutsideTheGeoPackageRange_KeepsTheTextAndCountsThemPerField()
    {
        var tempPath = CreateTempGeoPackagePath();
        static Feature Row(long id, object opened)
            => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty.Add("opened", opened).Add("closed", "2024-05-01"));

        try
        {
            var written = await GeoPackageExportWriter.WriteAsync(
                tempPath,
                AsAsyncEnumerable(Row(1, "infinity"), Row(2, "2024-05-01T00:00:00Z"), Row(3, "10000-01-01 00:00:00+00")),
                [new ExportField("opened", ExportFieldType.DateTime, true), new ExportField("closed", ExportFieldType.Date, true)],
                ExportGeometryType.None,
                4326,
                "EPSG:4326",
                null,
                CancellationToken.None);

            written.WrittenCount.Should().Be(3);
            written.OutOfRange.Describe().Should().Be("opened (2)");
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [UnitTest]
    public async Task WriteAsync_NotNullableFieldWithMissingOrNaNValue_WritesNullAndExports()
    {
        var tempPath = CreateTempGeoPackagePath();
        var fields = new[] { new ExportField("height_m", ExportFieldType.Double, Nullable: false) };
        static Feature Row(long id, params (string Key, object? Value)[] attrs) => Feature.Create(
            id, CreatePointWkb(id, id), attrs.Aggregate(ImmutableDictionary<string, object?>.Empty, (d, a) => d.Add(a.Key, a.Value)));
        try
        {
            var written = await GeoPackageExportWriter.WriteAsync(
                tempPath,
                AsAsyncEnumerable(Row(1), Row(2, ("height_m", null)), Row(3, ("height_m", double.NaN)), Row(4, ("height_m", 42.5))),
                fields, ExportGeometryType.Point, 4326, "EPSG:4326", null, CancellationToken.None);

            written.WrittenCount.Should().Be(4);
            (await ReadDoubleColumnAsync(tempPath, "height_m")).Should().Equal(null, null, null, 42.5);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    private static async Task<List<double?>> ReadDoubleColumnAsync(string tempPath, string column)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = tempPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {column} FROM features ORDER BY fid";
        var values = new List<double?>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add(reader.IsDBNull(0) ? null : reader.GetDouble(0));
        }

        return values;
    }

    // False positive: the second segment is a generated relative filename, never absolute.
    private static string CreateTempGeoPackagePath()
        => Path.Join(Path.GetTempPath(), $"gpkg-export-{Guid.NewGuid():N}.gpkg");

    private static Feature CreateFeature(long id, byte[] geometry)
        => Feature.Create(id, geometry, ImmutableDictionary<string, object?>.Empty);

    private static async IAsyncEnumerable<Feature> AsAsyncEnumerable(params Feature[] features)
    {
        foreach (var feature in features)
        {
            yield return feature;
            await Task.Yield();
        }
    }

    private static async Task<(long Z, long M)> ReadGeometryDimensionsAsync(string tempPath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = tempPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT z, m FROM gpkg_geometry_columns WHERE table_name = 'features' AND column_name = 'geom'";

        await using var reader = await cmd.ExecuteReaderAsync();
        var hasRow = await reader.ReadAsync();
        hasRow.Should().BeTrue();

        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<(string? DataTypeDefault, string GeometryColumnType, string GeometryTypeName)> ReadGeoPackageMetadataAsync(string tempPath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = tempPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT dflt_value FROM pragma_table_info('gpkg_contents') WHERE name = 'data_type'";
        var defaultRaw = await cmd.ExecuteScalarAsync();
        var defaultValue = defaultRaw is DBNull ? null : (string?)defaultRaw;

        cmd.CommandText = "SELECT type FROM pragma_table_info('features') WHERE name = 'geom'";
        var geometryColumnType = (string?)await cmd.ExecuteScalarAsync();

        cmd.CommandText = "SELECT geometry_type_name FROM gpkg_geometry_columns WHERE table_name = 'features' AND column_name = 'geom'";
        var geometryTypeName = (string?)await cmd.ExecuteScalarAsync();

        return (defaultValue, geometryColumnType!, geometryTypeName!);
    }

    private static byte[] CreatePointWkb(double x, double y)
        => new WkbWriter(NetTopologySuite.IO.ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: false)
            .Write(new Point(x, y) { SRID = 4326 });

    private static byte[] CreatePointWkbWithZ(double x, double y, double z)
        => new WkbWriter(NetTopologySuite.IO.ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false)
            .Write(new Point(new CoordinateZ(x, y, z)) { SRID = 4326 });

    private static byte[] CreatePointWkbWithZm(double x, double y, double z, double m)
        => new WkbWriter(NetTopologySuite.IO.ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: true)
            .Write(new Point(new CoordinateZM(x, y, z, m)) { SRID = 4326 });

    private static byte[] CreatePolygonWkb()
        => new WkbWriter(NetTopologySuite.IO.ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: false)
            .Write(new Polygon(new LinearRing([
                new Coordinate(0, 0),
                new Coordinate(1, 0),
                new Coordinate(1, 1),
                new Coordinate(0, 1),
                new Coordinate(0, 0)
            ]))
            { SRID = 4326 });
}
