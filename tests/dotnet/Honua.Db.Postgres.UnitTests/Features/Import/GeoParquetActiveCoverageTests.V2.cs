// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoParquetActiveCoverageTests
{
    [UnitTheory]
    [InlineData("with-geo", null, 4326)]
    [InlineData("native-only", null, 4326)]
    [InlineData("with-geo", "OGC:CRS84", 4326)]
    [InlineData("native-only", "OGC:CRS84", 4326)]
    [InlineData("with-geo", "EPSG:3857", 3857)]
    [InlineData("native-only", "EPSG:3857", 3857)]
    [InlineData("with-geo", "srid:3857", 3857)]
    [InlineData("native-only", "srid:3857", 3857)]
    [InlineData("with-geo", "srid:0", null)]
    [InlineData("native-only", "srid:0", null)]
    public async Task ReadStreamingAsync_GeoParquet2NativeGeometry_ResolvesEachCrsFormWithAndWithoutGeoKey(
        string metadataMode,
        string? parquetCrs,
        int? expectedSrid)
    {
        var includeGeoMetadata = metadataMode == "with-geo";
        var expectedCrs84Implied = parquetCrs is null;
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IncludeGeoMetadata = includeGeoMetadata,
            ParquetCrs = parquetCrs,
            X = expectedSrid == 3857 ? -14000d : -122.4194d,
            Y = expectedSrid == 3857 ? 6711000d : 37.7749d
        });

        using (var parquetSharp = new ParquetSharp.ParquetFileReader(stream, leaveOpen: true))
        {
            // Apache Arrow C++ decodes Thrift field 17 as native GEOMETRY, while ParquetSharp 23.0.0.1's
            // managed wrapper has not yet bound GeometryLogicalType and surfaces its exact C++ enum name.
            Action readLogicalType = () => _ = parquetSharp.FileMetaData.Schema.Column(2).LogicalType;
            readLogicalType.Should().Throw<ArgumentOutOfRangeException>()
                .WithMessage("*unknown logical type Geometry*");
        }

        stream.Position = 0;
        var metadata = await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        metadata.Srid.Should().Be(expectedSrid);
        metadata.Crs84Implied.Should().Be(expectedCrs84Implied);
        metadata.UnsupportedReason.Should().BeNull();

        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
        {
            features.Add(feature);
        }

        var row = features.Should().ContainSingle().Subject;
        row.Geometry.Coordinate.X.Should().BeApproximately(expectedSrid == 3857 ? -14000d : -122.4194d, 1e-9);
        row.Attributes["name"].Should().Be("Test Feature");
    }

    [UnitTheory]
    [InlineData("with-geo", "inline")]
    [InlineData("native-only", "inline")]
    [InlineData("with-geo", "key-ref")]
    [InlineData("native-only", "key-ref")]
    public async Task ReadStreamingAsync_GeoParquet2ProjJsonAndKeyRef_ResolvesSrid(
        string metadataMode,
        string crsReferenceMode)
    {
        var includeGeoMetadata = metadataMode == "with-geo";
        var useKeyReference = crsReferenceMode == "key-ref";
        GeoParquetProjJsonCatalog.TryGetProjJson(3857, out var projJson).Should().BeTrue();
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IncludeGeoMetadata = includeGeoMetadata,
            ParquetCrs = useKeyReference ? "projjson:honua_crs_3857" : projJson,
            ExtraFileMetadata = useKeyReference
                ? new Dictionary<string, string> { ["honua_crs_3857"] = projJson! }
                : null,
            IncludeGeoCrsProperty = includeGeoMetadata,
            GeoCrs = includeGeoMetadata ? JsonNode.Parse(projJson!) : null
        });

        var metadata = await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        metadata.Srid.Should().Be(3857);
        metadata.Crs84Implied.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("with-geo")]
    [InlineData("native-only")]
    public async Task ReadStreamingAsync_GeoParquet2SphericalGeography_ImportsVerticesWithNonPlanarEdges(string metadataMode)
    {
        var includeGeoMetadata = metadataMode == "with-geo";
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IsGeography = true,
            GeographyAlgorithm = 0,
            IncludeGeoMetadata = includeGeoMetadata,
            GeoEdges = includeGeoMetadata ? "spherical" : null
        });

        var metadata = await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        metadata.UnsupportedReason.Should().BeNull();
        metadata.Srid.Should().Be(4326);
        metadata.Warnings.Should().Contain(GeoParquetReader.SphericalEdgesImportedWarning);

        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
        {
            features.Add(feature);
        }

        var row = features.Should().ContainSingle().Subject;
        (row.Geometry.Coordinate.X, row.Geometry.Coordinate.Y).Should().Be((-122.4194, 37.7749));
        row.Should().BeAssignableTo<IImportGeometrySource>().Which.HasPlanarEdges.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(4267)]
    [InlineData(4979)]
    public async Task ReadStreamingAsync_GeoParquet2SphericalGeographyInGeographicCrsOutsideDistanceSafeSet_ImportsWithWarning(int srid)
    {
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IsGeography = true,
            GeographyAlgorithm = 0,
            IncludeGeoMetadata = false,
            ParquetCrs = $"EPSG:{srid}"
        });

        var metadata = await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        metadata.UnsupportedReason.Should().BeNull();
        metadata.Srid.Should().Be(srid);
        metadata.Warnings.Should().Contain(GeoParquetReader.SphericalEdgesImportedWarning);
    }

    [UnitTheory]
    [InlineData(1, "vincenty", "native-only")]
    [InlineData(2, "thomas", "with-geo")]
    [InlineData(3, "andoyer", "native-only")]
    [InlineData(4, "karney", "with-geo")]
    public async Task ReadStreamingAsync_GeoParquet2Geography_RefusesNonPlanarEdgesClearly(
        int algorithmCode,
        string algorithmName,
        string metadataMode)
    {
        var includeGeoMetadata = metadataMode == "with-geo";
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IsGeography = true,
            GeographyAlgorithm = algorithmCode,
            IncludeGeoMetadata = includeGeoMetadata,
            GeoEdges = includeGeoMetadata ? algorithmName : null
        });

        using (var parquetSharp = new ParquetSharp.ParquetFileReader(stream, leaveOpen: true))
        {
            Action readLogicalType = () => _ = parquetSharp.FileMetaData.Schema.Column(2).LogicalType;
            readLogicalType.Should().Throw<ArgumentOutOfRangeException>()
                .WithMessage("*unknown logical type Geography*");
        }

        stream.Position = 0;
        var metadata = await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        metadata.UnsupportedReason.Should().Contain(algorithmName).And.Contain("planar and spherical");

        var read = async () =>
        {
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
            {
                throw new InvalidOperationException("An unsupported non-planar feature must not be yielded.");
            }
        };
        await read.Should().ThrowAsync<NotSupportedException>().WithMessage($"*{algorithmName}*planar*");
    }

    [UnitTheory]
    [InlineData("EPSG:999999")]
    [InlineData("srid:999999")]
    [InlineData("CUSTOM:42")]
    public async Task ExtractMetadataAsync_GeoParquet2UnresolvableCrs_RefusesRatherThanDefaultingTo4326(string parquetCrs)
    {
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IncludeGeoMetadata = false,
            ParquetCrs = parquetCrs
        });

        var act = () => GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*cannot be resolved*");
    }

    [UnitTest]
    public async Task ExtractMetadataAsync_GeoParquet2ConflictingParquetAndGeoCrs_RejectsFile()
    {
        GeoParquetProjJsonCatalog.TryGetProjJson(3857, out var projJson3857).Should().BeTrue();
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IncludeGeoMetadata = true,
            ParquetCrs = "EPSG:4326",
            IncludeGeoCrsProperty = true,
            GeoCrs = JsonNode.Parse(projJson3857!)
        });

        var act = () => GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*conflicts*Parquet logical type*");
    }

    [UnitTest]
    public async Task ExtractMetadataAsync_GeoParquet2GeoArrowEncoding_RejectsRemovedEncoding()
    {
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IncludeGeoMetadata = true,
            GeoEncoding = "point"
        });

        var act = () => GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*GeoParquet 2.0*WKB*");
    }
}
