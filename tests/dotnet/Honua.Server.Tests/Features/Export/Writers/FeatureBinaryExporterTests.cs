// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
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
using NetTopologySuite.IO.Esri;
using Xunit;

namespace Honua.Server.Tests.Features.Export.Writers;

[Trait("Tier", "Fast")]
public sealed class FeatureBinaryExporterTests
{
    public static TheoryData<MetadataV2GeometryType> GeometryTypes =>
    [
        MetadataV2GeometryType.Point,
        MetadataV2GeometryType.LineString,
        MetadataV2GeometryType.Polygon
    ];

    [Theory]
    [MemberData(nameof(GeometryTypes))]
    public async Task WriteAsync_Shapefile_RoundTripsGeometryAndAttributes(MetadataV2GeometryType geometryType)
    {
        var exporter = new FeatureBinaryExporter(NullLogger<FeatureBinaryExporter>.Instance);
        var request = BuildRequest(FeatureBinaryExportFormat.Shapefile, geometryType);
        using var output = new MemoryStream();

        var result = await exporter.WriteAsync(request, output, CancellationToken.None);

        result.ContentType.Should().Be("application/zip");
        result.FileExtension.Should().Be(".zip");
        result.WrittenCount.Should().Be(1);

        output.Position = 0;
        var extractDir = Path.Join(Path.GetTempPath(), $"honua-shp-test-{Guid.NewGuid():N}");
        try
        {
            using (var archive = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
            {
                archive.ExtractToDirectory(extractDir);
            }

            var shpPath = Directory.GetFiles(extractDir, "*.shp").Single();
            using var reader = Shapefile.OpenRead(shpPath);
            reader.Read().Should().BeTrue();
            reader.Fields["name"].Value.Should().Be("alpha");
        }
        finally
        {
            if (Directory.Exists(extractDir))
            {
                Directory.Delete(extractDir, recursive: true);
            }
        }
    }

    [Theory]
    [MemberData(nameof(GeometryTypes))]
    public async Task WriteAsync_GeoPackage_WritesReadableSqliteArtifact(MetadataV2GeometryType geometryType)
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
            cmd.CommandText = "SELECT COUNT(*) FROM features";
            Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture).Should().Be(1);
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
    public async Task WriteAsync_FlatGeobuf_RoundTripsGeometryAndAttributes(MetadataV2GeometryType geometryType)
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

    private static FeatureBinaryExportRequest BuildRequest(
        FeatureBinaryExportFormat format,
        MetadataV2GeometryType geometryType)
    {
        var geometry = CreateGeometry(geometryType);
        var wkb = new WKBWriter().Write(geometry);
        var attributes = ImmutableDictionary.CreateRange<string, object?>(
            [new KeyValuePair<string, object?>("name", "alpha")]);
        var feature = Feature.Create(1, wkb, attributes);

        return new FeatureBinaryExportRequest
        {
            Format = format,
            LayerName = "sample",
            Fields = [new FeatureBinaryExportField("name", MetadataV2FieldType.String, Nullable: true)],
            GeometryType = geometryType,
            Srid = 4326,
            SrsName = "EPSG:4326",
            Features = SingleFeatureAsync(feature)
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
            ])) { SRID = 4326 },
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
        };

    private static async IAsyncEnumerable<Feature> SingleFeatureAsync(
        Feature feature,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        yield return feature;
        await Task.CompletedTask.ConfigureAwait(false);
    }
}
