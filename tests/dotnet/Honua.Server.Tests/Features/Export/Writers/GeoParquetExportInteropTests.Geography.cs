// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Infrastructure.Services;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Tests.ParquetUnitSupport;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed partial class GeoParquetExportInteropTests
{
    private const short BoundingBoxField = 1;
    private const short GeometryTypesField = 2;

    [UnitTheory]
    [InlineData(GeoParquetOutputVersion.V2_0)]
    [InlineData(GeoParquetOutputVersion.V1_1)]
    [Operation(Operations.Export)]
    public async Task Export_GeodesicLayer_DeclaresSphericalEdgesAndReimports(GeoParquetOutputVersion version)
    {
        var retainedRoot = Environment.GetEnvironmentVariable("HONUA_GEOPARQUET_INTEROP_DIR");
        var directory = retainedRoot ?? Path.Join(Path.GetTempPath(), $"honua-geoparquet-geography-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, $"honua-{(version == GeoParquetOutputVersion.V2_0 ? "2.0" : "1.1")}-geography.parquet");
        try
        {
            var request = Request(version, 4326) with { HasGeodesicGeometry = true };
            (await GeoParquetExportWriter.WriteAsync(path, Rows(4326), request, CancellationToken.None)).Should().Be(Places.Length);

            await using var stream = File.OpenRead(path);
            AssertSphericalGeoMetadata(stream);
            AssertGeographyColumn(stream, version);

            var metadata = await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
            metadata.UnsupportedReason.Should().BeNull();
            metadata.Warnings.Should().Contain(GeoParquetReader.SphericalEdgesImportedWarning);
            var imported = new Dictionary<string, (double X, double Y)>();
            await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
            {
                feature.Should().BeAssignableTo<IImportGeometrySource>().Which.HasPlanarEdges.Should().BeFalse();
                imported.Add((string)feature.Attributes["name"], (feature.Geometry.Coordinate.X, feature.Geometry.Coordinate.Y));
            }

            imported.Should().Equal(Places.ToDictionary(place => place.Name, place => (place.Lon, place.Lat)));
        }
        finally
        {
            if (retainedRoot is null)
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [UnitTheory]
    [InlineData(GeoParquetOutputVersion.V2_0)]
    [InlineData(GeoParquetOutputVersion.V1_1)]
    [Operation(Operations.Export)]
    public async Task Export_PlanarLayer_DeclaresNoEdgesAndKeepsTheGeometryType(GeoParquetOutputVersion version)
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-geoparquet-planar-{Guid.NewGuid():N}.parquet");
        try
        {
            await GeoParquetExportWriter.WriteAsync(path, Rows(4326), Request(version, 4326), CancellationToken.None);

            await using var stream = File.OpenRead(path);
            GeoColumnMetadata(stream).TryGetProperty("edges", out _).Should().BeFalse("an omitted edges key means planar");
            var native = ParquetGeospatialSchemaReader.Read(stream);
            if (version == GeoParquetOutputVersion.V2_0)
            {
                native.Should().ContainSingle().Which.Kind.Should().Be(ParquetGeospatialKind.Geometry);
            }
            else
            {
                native.Should().BeEmpty();
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Export_GeodesicLayerWithGeometryAttribute_StillWritesSphericalGeography()
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-geoparquet-geog-collision-{Guid.NewGuid():N}.parquet");
        try
        {
            var request = Request(GeoParquetOutputVersion.V2_0, 4326) with
            {
                HasGeodesicGeometry = true,
                Fields =
                [
                    new ExportField("objectid", ExportFieldType.BigInteger, false),
                    new ExportField("geometry", ExportFieldType.String, true),
                    new ExportField("name", ExportFieldType.String, true),
                ],
            };
            await GeoParquetExportWriter.WriteAsync(path, Rows(4326), request, CancellationToken.None);

            await using var stream = File.OpenRead(path);
            var column = ParquetGeospatialSchemaReader.Read(stream).Should().ContainSingle().Subject;
            column.Kind.Should().Be(ParquetGeospatialKind.Geography);
            column.EdgeAlgorithm.Should().Be("spherical");
            stream.Position = 0;
            using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
            using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
            var primary = geo.RootElement.GetProperty("primary_column").GetString()!;
            primary.Should().NotBe("geometry");
            geo.RootElement.GetProperty("columns").GetProperty(primary).GetProperty("edges").GetString().Should().Be("spherical");
            geo.RootElement.GetProperty("columns").GetProperty(primary).TryGetProperty("covering", out _).Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AssertSphericalGeoMetadata(Stream stream)
    {
        var column = GeoColumnMetadata(stream);
        column.GetProperty("edges").GetString().Should().Be("spherical");
        column.TryGetProperty("covering", out _).Should().BeFalse("vertex boxes do not bound spherical edges");
        using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
        reader.Schema.FieldsList.Select(static field => field.Name).Should().NotContain("bbox");
        stream.Position = 0;
    }

    // A 2.0 geography column is a native GEOGRAPHY with the spherical algorithm; its row groups state
    // geometry types but no vertex box, which would not bound edges that bulge toward a pole.
    private static void AssertGeographyColumn(Stream stream, GeoParquetOutputVersion version)
    {
        var native = ParquetGeospatialSchemaReader.Read(stream);
        if (version == GeoParquetOutputVersion.V1_1)
        {
            native.Should().BeEmpty();
            return;
        }

        var column = native.Should().ContainSingle().Subject;
        column.Kind.Should().Be(ParquetGeospatialKind.Geography);
        column.EdgeAlgorithm.Should().Be("spherical");
        column.Crs.Should().BeNull("an omitted Parquet crs is the OGC:CRS84 default");

        var (footer, _) = ParquetFooter.Read(stream);
        foreach (var rowGroup in ParquetFooter.RowGroups(footer))
        {
            var statistics = ParquetFooter.ColumnMetadata(rowGroup, "geometry").StructField(GeospatialStatisticsField);
            statistics.Has(BoundingBoxField).Should().BeFalse();
            statistics.ListField(GeometryTypesField).Should().Equal(OgcPointType);
        }

        stream.Position = 0;
        using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
        using var extension = JsonDocument.Parse(reader.Schema.GetFieldByName("geometry").Metadata!["ARROW:extension:metadata"]);
        extension.RootElement.GetProperty("edges").GetString().Should().Be("spherical");
        stream.Position = 0;
    }

    private static JsonElement GeoColumnMetadata(Stream stream)
    {
        stream.Position = 0;
        using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        stream.Position = 0;
        return geo.RootElement.GetProperty("columns").GetProperty("geometry").Clone();
    }
}
