// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoParquetActiveCoverageTests
{
    private const string WriterControlName = "Writer control";

    [UnitTheory]
    [InlineData("v2-pyarrow-crs-omitted.parquet", 4326, true)]
    [InlineData("v2-pyarrow-projjson-3857.parquet", 3857, false)]
    [InlineData("v2-pyarrow-srid-3857.parquet", 3857, false)]
    [InlineData("v2-pyarrow-srid-0.parquet", null, false)]
    [InlineData("v2-pyarrow-epsg-3857.parquet", 3857, false)]
    [InlineData("v2-geopandas-4326.parquet", 4326, true)]
    [InlineData("v2-geopandas-3857.parquet", 3857, false)]
    [InlineData("v2-duckdb-geo-crs84.parquet", 4326, false)]
    [InlineData("v2-duckdb-geo-3857.parquet", 3857, false)]
    [InlineData("v2-duckdb-native-4326.parquet", 4326, false)]
    [InlineData("v2-duckdb-native-untyped.parquet", 4326, true)]
    [InlineData("v2-gdal-geo-4326.parquet", 4326, true)]
    [InlineData("v2-gdal-geo-3857.parquet", 3857, false)]
    [InlineData("v2-gdal-geo-no-crs.parquet", null, false)]
    [InlineData("v2-gdal-native-4326.parquet", 4326, true)]
    [InlineData("v2-gdal-native-3857.parquet", 3857, false)]
    public async Task GeoParquet2FromCurrentWriters_ReaderAndPreviewResolveTheDeclaredCrs(
        string fileName, int? expectedSrid, bool expectedCrs84Implied)
    {
        await using (var metadataStream = OpenWriterFixture(fileName))
        {
            var metadata = await GeoParquetReader.ExtractMetadataAsync(metadataStream, CancellationToken.None);
            metadata.Srid.Should().Be(expectedSrid);
            metadata.Crs84Implied.Should().Be(expectedCrs84Implied);
            metadata.UnsupportedReason.Should().BeNull();
        }

        await using (var readerStream = OpenWriterFixture(fileName))
        {
            var features = new List<NetTopologySuite.Features.IFeature>();
            await foreach (var feature in GeoParquetReader.ReadStreamingAsync(readerStream, new ImportLimits(), CancellationToken.None))
            {
                features.Add(feature);
            }

            var row = features.Should().ContainSingle().Subject;
            var isMercator = fileName.Contains("3857", StringComparison.Ordinal) || expectedSrid is null;
            row.Geometry.Coordinate.X.Should().BeApproximately(isMercator ? -13627665.27 : -122.4194, 1e-6);
            row.Geometry.Coordinate.Y.Should().BeApproximately(isMercator ? 4547675.35 : 37.7749, 1e-6);
            row.Attributes["name"].Should().Be(WriterControlName);
        }

        await using var previewStream = OpenWriterFixture(fileName);
        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(previewStream, fileName);
        preview.TotalFeatureCount.Should().Be(1);
        preview.DetectedSrid.Should().Be(expectedSrid);
    }

    [UnitTheory]
    [InlineData("v2-pyarrow-geography.parquet")]
    [InlineData("v2-gdal-native-geography.parquet")]
    public async Task GeoParquet2GeographyFromCurrentWriters_ImportsWithSphericalEdges(string fileName)
    {
        await using var stream = OpenWriterFixture(fileName);
        var metadata = await GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        metadata.UnsupportedReason.Should().BeNull();
        metadata.Warnings.Should().Contain(GeoParquetReader.SphericalEdgesImportedWarning);

        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
        {
            features.Add(feature);
        }

        features.Should().NotBeEmpty();
        features.Should().AllSatisfy(feature =>
            feature.Should().BeAssignableTo<IImportGeometrySource>().Which.HasPlanarEdges.Should().BeFalse());
    }

    [UnitTheory]
    [InlineData("v2-pyarrow-unprefixed-srid.parquet", "*not a supported PROJJSON, authority:code, srid:N*")]
    [InlineData("v2-geopandas-no-crs.parquet", "*conflicts with the Parquet logical type*")]
    public async Task GeoParquet2AmbiguousCrsFromCurrentWriters_IsRefusedRatherThanGuessed(string fileName, string message)
    {
        await using var stream = OpenWriterFixture(fileName);
        var act = () => GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage(message);
    }

    private static FileStream OpenWriterFixture(string fileName)
        => File.OpenRead(Path.Join(AppContext.BaseDirectory, "TestData", "GeoParquet", fileName));
}
