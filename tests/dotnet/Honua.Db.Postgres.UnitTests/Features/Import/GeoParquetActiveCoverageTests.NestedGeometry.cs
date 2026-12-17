// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoParquetActiveCoverageTests
{
    private const string NestedGeometryRefusal =
        "Parquet geospatial column 'geometry' is nested inside struct 'location'; only top-level GEOMETRY or GEOGRAPHY columns can be imported.";

    [UnitTheory]
    [InlineData("geometry", "with-geo")]
    [InlineData("geometry", "native-only")]
    [InlineData("geography", "with-geo")]
    public async Task ReadStreamingAsync_GeoParquet2GeometryInsideStruct_RefusesWithTheNestedPath(string columnKind, string metadataMode)
    {
        await using var stream = await NestedGeometryStreamAsync(columnKind, metadataMode);

        var extract = () => GeoParquetReader.ExtractMetadataAsync(stream, CancellationToken.None);
        await extract.Should().ThrowAsync<InvalidDataException>().WithMessage(NestedGeometryRefusal);

        var read = async () =>
        {
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
            {
                throw new InvalidOperationException("A file whose geometry is nested must not yield features.");
            }
        };
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage(NestedGeometryRefusal);
    }

    [UnitTest]
    public async Task ImportFileAsync_GeoParquet2GeometryInsideStruct_RejectsBeforeDatabaseAccess()
    {
        await using var stream = await NestedGeometryStreamAsync("geometry", "native-only");
        var service = PreviewImportServiceFactory.Create();

        var result = await service.ImportFileAsync(new ImportRequest
        {
            FileStream = stream,
            FileName = "nested-geometry.parquet",
            TableName = "nested_geometry_geoparquet",
            TargetSrid = 4326,
            LoadMode = ImportLoadMode.Replace
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("nested inside struct 'location'");
    }

    private static Task<MemoryStream> NestedGeometryStreamAsync(string columnKind, string metadataMode)
    {
        var isGeography = string.Equals(columnKind, "geography", StringComparison.Ordinal);
        var includeGeoMetadata = string.Equals(metadataMode, "with-geo", StringComparison.Ordinal);
        return GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            GeometryParentStruct = "location",
            IsGeography = isGeography,
            GeographyAlgorithm = isGeography ? 0 : null,
            IncludeGeoMetadata = includeGeoMetadata,
            GeoEdges = isGeography && includeGeoMetadata ? "spherical" : null
        });
    }
}
