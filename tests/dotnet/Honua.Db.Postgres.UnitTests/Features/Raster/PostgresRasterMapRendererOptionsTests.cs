// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresRasterMapRendererOptionsTests
{
    [Theory]
    [InlineData(1, "QUALITY=10")]
    [InlineData(10, "QUALITY=10")]
    [InlineData(100, "QUALITY=100")]
    public void BuildGdalCreationOptions_JpegFormat_ClampsQualityToGdalRange(
        int quality,
        string expectedOption)
    {
        var options = PostgresRasterMapRenderer.BuildGdalCreationOptions(
            "JPEG",
            CreateRequest(RasterFormat.JPEG, quality));

        options.Should().Equal(expectedOption);
    }

    [Fact]
    public void BuildGdalCreationOptions_GtiffFormat_ClampsJpegQualityToGdalRange()
    {
        var options = PostgresRasterMapRenderer.BuildGdalCreationOptions(
            "GTiff",
            CreateRequest(RasterFormat.TIFF, 1));

        options.Should().Equal("COMPRESS=JPEG", "JPEG_QUALITY=10");
    }

    [Fact]
    public void BuildRenderSql_GtiffWithQuality_GuardsJpegCompressionToEightBitBands()
    {
        var tables = new MapRenderTables("raster_data", new RasterBlockSql(null));
        var sql = PostgresRasterMapRenderer.BuildRenderSql(tables, [1], CreateRequest(RasterFormat.TIFF, 80));

        sql.CommandText.Should().Contain("ST_BandPixelType(rast, n) <> '8BUI'");
        sql.CommandText.Should().Contain("NULL::text[]");
    }

    [Fact]
    public void BuildRenderSql_BboxInKnownCrs_LooksUpAreaOfUseOncePerRasterSrid()
    {
        var request = CreateRequest(RasterFormat.PNG, 80) with { BoundingBoxCrs = 4326, Crs = 4326 };
        var tables = new MapRenderTables("raster_data", new RasterBlockSql(null));

        var sql = PostgresRasterMapRenderer.BuildRenderSql(tables, [1], request).CommandText;

        sql.Should().Contain("FROM (SELECT DISTINCT srid AS raster_srid FROM source)");
        sql.Split("CROSS JOIN LATERAL postgis_srs(").Should().HaveCount(3, "only the raster selection and the frame look it up");
    }

    private static MapRenderRequest CreateRequest(RasterFormat format, int quality)
        => new()
        {
            BoundingBox = [-180d, -90d, 180d, 90d],
            Width = 256,
            Height = 256,
            Format = format,
            Quality = quality
        };
}
