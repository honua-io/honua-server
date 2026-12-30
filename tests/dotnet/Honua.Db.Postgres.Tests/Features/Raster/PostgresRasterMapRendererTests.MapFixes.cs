// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterMapRendererTests
{
    [IntegrationTheory]
    [InlineData("32BF", 123.5)]
    [InlineData("16BSI", -42.0)]
    public async Task RenderCollectionMapAsync_GtiffWithQualityOnNonEightBitRaster_SucceedsWithoutJpegCompression(
        string pixelType,
        double pixelValue)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SELECT insert_raster_data({LayerId}, 'non8-{pixelType}', ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '{pixelType}'::text, {pixelValue}, NULL));"),
                schemaName);

            var result = await CreateRenderer(schemaName).RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest
                {
                    BoundingBox = [0d, 0d, 1d, 1d],
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 1,
                    Height = 1,
                    Format = RasterFormat.TIFF,
                    Quality = 80
                });

            result.Data.Should().NotBeEmpty();
            result.ContentType.Should().Be("image/tiff");
            (await ReadTopLeftPixelAsync(schemaName, result.Data)).Should().BeApproximately(pixelValue, 0.01);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }
}
