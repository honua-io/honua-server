// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreExportCorrectnessTests
{
    [IntegrationTheory]
    [InlineData("32BF", 123.5)]
    [InlineData("16BSI", -42.0)]
    public async Task ExportImageAsync_JpegCompressionOnNonEightBitRaster_OmitsJpegCompressionAndPreservesPixels(
        string pixelType,
        double pixelValue)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertGridRasterAsync(
                schemaName,
                $"non8-jpeg-{pixelType}",
                new RasterGrid(
                    $"'{pixelType}'::text, 0, NULL",
                    string.Create(CultureInfo.InvariantCulture, $"ARRAY[ARRAY[{pixelValue}]]::double precision[][]"))
                {
                    Side = 1
                });

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    TiffCompression = TiffCompression.JPEG,
                    Quality = 80
                });

            exported.Data.Should().NotBeEmpty();
            exported.ContentType.Should().Be("image/tiff");
            var (_, values) = await ReadBandValuesAsync(schemaName, exported.Data);
            values.Should().Contain(pixelValue.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }
}
