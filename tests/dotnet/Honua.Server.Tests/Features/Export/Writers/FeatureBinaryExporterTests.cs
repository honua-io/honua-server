// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using FlatGeobuf.NTS;
using FluentAssertions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Io.Export;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace Honua.Server.Tests.Features.Export.Writers;

[Trait("Tier", "Fast")]
public sealed class FeatureBinaryExporterTests
{
    public static TheoryData<MetadataV2GeometryType, int> GeometryTypes => new()
    {
        { MetadataV2GeometryType.Point, 1 },
        { MetadataV2GeometryType.LineString, 3 },
        { MetadataV2GeometryType.Polygon, 5 }
    };

    [Theory]
    [MemberData(nameof(GeometryTypes))]
    public async Task WriteAsync_Shapefile_WritesValidZipHeaderAndAttributes(
        MetadataV2GeometryType geometryType,
        int expectedShapeType)
    {
        var exporter = new FeatureBinaryExporter(NullLogger<FeatureBinaryExporter>.Instance);
        var request = BuildRequest(FeatureBinaryExportFormat.Shapefile, geometryType);
        using var output = new MemoryStream();

        var result = await exporter.WriteAsync(request, output, CancellationToken.None);

        result.ContentType.Should().Be("application/zip");
        result.FileExtension.Should().Be(".zip");
        result.WrittenCount.Should().Be(1);

        output.Position = 0;
        using var archive = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
        archive.Entries.Select(e => Path.GetExtension(e.Name)).Should().Contain([".shp", ".shx", ".dbf"]);

        var shpBytes = ReadZipEntry(archive, ".shp");
        BinaryPrimitives.ReadInt32BigEndian(shpBytes.AsSpan(0, 4)).Should().Be(9994);
        BinaryPrimitives.ReadInt32LittleEndian(shpBytes.AsSpan(32, 4)).Should().Be(expectedShapeType);

        var dbfBytes = ReadZipEntry(archive, ".dbf");
        BinaryPrimitives.ReadUInt32LittleEndian(dbfBytes.AsSpan(4, 4)).Should().Be(1);
        Encoding.UTF8.GetString(dbfBytes).Should().Contain("alpha");
    }

    [Theory]
    [MemberData(nameof(GeometryTypes))]
    public async Task WriteAsync_GeoPackage_WritesReadableSqliteArtifact(
        MetadataV2GeometryType geometryType,
        int _)
    {
        var exporter = new FeatureBinaryExporter(NullLogger<FeatureBinaryExporter>.Instance);
        var request = BuildRequest(FeatureBinaryExportFormat.GeoPackage, geometryType);
        var gpkgPath = Path.Join(Path.GetTempPath(), $"honua-gpkg-test-{Guid.NewGuid():N}.gpkg");
        try
        {
            await using (var output = File.Create(gpkgPath))
            {
                var result = await exporter.WriteAsync(request, output, CancellationToken.None);
                result.ContentType.Should().Be("application/geopackage+sqlite3");
                result.FileExtension.Should().Be(".gpkg");
                result.WrittenCount.Should().Be(1);
            }

            await using var conn = new SqliteConnection($"Data Source={gpkgPath};Pooling=false");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*), MIN(objectid) FROM features";
            await using var reader = await cmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetInt64(0).Should().Be(1);
            reader.GetInt64(1).Should().Be(1);
        }
        finally
        {
            if (File.Exists(gpkgPath))
            {
                File.Delete(gpkgPath);
            }
        }
    }

    [Theory]
    [MemberData(nameof(GeometryTypes))]
    public async Task WriteAsync_FlatGeobuf_RoundTripsGeometryAndAttributes(
        MetadataV2GeometryType geometryType,
        int _)
    {
        var exporter = new FeatureBinaryExporter(NullLogger<FeatureBinaryExporter>.Instance);
        var request = BuildRequest(FeatureBinaryExportFormat.FlatGeobuf, geometryType);
        using var output = new MemoryStream();

        var result = await exporter.WriteAsync(request, output, CancellationToken.None);

        result.ContentType.Should().Be("application/flatgeobuf");
        result.FileExtension.Should().Be(".fgb");
        result.WrittenCount.Should().Be(1);

        var bytes = output.ToArray();
        bytes.Take(4).Should().Equal(0x66, 0x67, 0x62, 0x03);
        using var readStream = new MemoryStream(bytes);
        var decoded = FeatureCollectionConversions.Deserialize(readStream, null).ToArray();
        decoded.Should().ContainSingle();
        decoded[0].Attributes["name"].Should().Be("alpha");
        decoded[0].Geometry.Should().NotBeNull();
    }

    [Fact]
    public async Task WriteAsync_FlatGeobufWithPreserveInputOrder_KeepsRequestedOrder()
    {
        var exporter = new FeatureBinaryExporter(NullLogger<FeatureBinaryExporter>.Instance);
        var writer = new WKBWriter();
        var fields = BuildDefaultFields();
        var resource = BuildResource(fields, MetadataV2GeometryType.Point);
        var first = Feature.Create(
            10,
            writer.Write(new Point(-122.1, 37.9) { SRID = 4326 }),
            ImmutableDictionary.CreateRange<string, object?>([new KeyValuePair<string, object?>("name", "zulu")]));
        var second = Feature.Create(
            20,
            writer.Write(new Point(-122.5, 37.7) { SRID = 4326 }),
            ImmutableDictionary.CreateRange<string, object?>([new KeyValuePair<string, object?>("name", "alpha")]));
        var request = new FeatureBinaryExportRequest
        {
            Format = FeatureBinaryExportFormat.FlatGeobuf,
            Resource = resource,
            LayerName = "sample",
            Fields = fields,
            GeometryType = MetadataV2GeometryType.Point,
            Srid = 4326,
            Ordering = FeatureBinaryExportOrder.PreserveInput,
            Features = FeaturesAsync([first, second])
        };
        using var output = new MemoryStream();

        await exporter.WriteAsync(request, output, CancellationToken.None);

        using var readStream = new MemoryStream(output.ToArray());
        var names = FeatureCollectionConversions.Deserialize(readStream, null)
            .Select(f => f.Attributes["name"])
            .ToArray();
        names.Should().Equal("zulu", "alpha");
    }

    [Fact]
    public void MapFieldType_DecimalAndTimestampOffset_UseCanonicalExportMappings()
    {
        ExportEndpoints.MapFieldType(MetadataV2FieldType.Decimal).Should().Be(ExportFieldType.Double);
        ExportEndpoints.MapFieldType(MetadataV2FieldType.TimestampOffset).Should().Be(ExportFieldType.DateTime);
    }

    [Fact]
    public async Task WriteAsync_EmptyFlatGeobuf_WritesValidEmptyFile()
    {
        var exporter = new FeatureBinaryExporter(NullLogger<FeatureBinaryExporter>.Instance);
        var fields = BuildDefaultFields();
        var request = new FeatureBinaryExportRequest
        {
            Format = FeatureBinaryExportFormat.FlatGeobuf,
            Resource = BuildResource(fields, MetadataV2GeometryType.Point),
            LayerName = "empty",
            Fields = fields,
            GeometryType = MetadataV2GeometryType.Point,
            Srid = 4326,
            Features = FeaturesAsync([])
        };
        using var output = new MemoryStream();

        var result = await exporter.WriteAsync(request, output, CancellationToken.None);

        result.WrittenCount.Should().Be(0);
        var bytes = output.ToArray();
        bytes.Take(4).Should().Equal(0x66, 0x67, 0x62, 0x03);
        using var readStream = new MemoryStream(bytes);
        FeatureCollectionConversions.Deserialize(readStream, null).Should().BeEmpty();
    }

    private static byte[] ReadZipEntry(ZipArchive archive, string extension)
    {
        var entry = archive.Entries.Single(e => Path.GetExtension(e.Name).Equals(extension, StringComparison.OrdinalIgnoreCase));
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static MetadataV2Field[] BuildDefaultFields()
        =>
        [
            new MetadataV2Field
            {
                Name = "objectid",
                Type = MetadataV2FieldType.BigInteger,
                Nullable = false,
                SemanticRoles = ["id.primary"]
            },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true }
        ];

    private static MetadataV2Object BuildResource(MetadataV2Field[] fields, MetadataV2GeometryType geometryType)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-sample", Name = "sample" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = fields,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = geometryType
            }
        };

    private static FeatureBinaryExportRequest BuildRequest(
        FeatureBinaryExportFormat format,
        MetadataV2GeometryType geometryType)
    {
        var fields = BuildDefaultFields();
        var wkb = new WKBWriter().Write(CreateGeometry(geometryType));
        var attributes = ImmutableDictionary.CreateRange<string, object?>(
            [new KeyValuePair<string, object?>("name", "alpha")]);
        var feature = Feature.Create(1, wkb, attributes);

        return new FeatureBinaryExportRequest
        {
            Format = format,
            Resource = BuildResource(fields, geometryType),
            LayerName = "sample",
            Fields = fields,
            GeometryType = geometryType,
            Srid = 4326,
            SrsName = "EPSG:4326",
            Features = FeaturesAsync([feature])
        };
    }

    private static Geometry CreateGeometry(MetadataV2GeometryType type)
        => type switch
        {
            MetadataV2GeometryType.Point => new Point(-122.4, 37.8) { SRID = 4326 },
            MetadataV2GeometryType.LineString => new LineString([new Coordinate(-122.4, 37.8), new Coordinate(-122.3, 37.9)]) { SRID = 4326 },
            MetadataV2GeometryType.Polygon => new Polygon(new LinearRing(
            [
                new Coordinate(-122.4, 37.8),
                new Coordinate(-122.3, 37.8),
                new Coordinate(-122.3, 37.9),
                new Coordinate(-122.4, 37.9),
                new Coordinate(-122.4, 37.8)
            ]))
            { SRID = 4326 },
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
        };

    private static async IAsyncEnumerable<Feature> FeaturesAsync(
        Feature[] features,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var feature in features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return feature;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }
}
