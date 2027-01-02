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
    private const int SridWithoutAreaOfUse = 990217;
    private const double SeededPixelValue = 120d;

    [IntegrationTheory]
    [InlineData(32623, new[] { 400000d, -2660000d }, new[] { -46d, -26d, -44d, -24d })]
    [InlineData(32760, new[] { 830000d, 8118000d }, new[] { -179.9d, -18d, -178d, -17d })]
    public async Task RenderCollectionMapAsync_GeographicBboxOutsideUtmAreaOfUse_RendersRaster(
        int rasterSrid, double[] upperLeft, double[] bbox)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedProjectedRasterAsync(schemaName, rasterSrid, (upperLeft[0], upperLeft[1], CellSize: 50000d));

            var result = await RenderPngAsync(schemaName, bbox, bboxSrid: 4326);

            result.Srid.Should().Be(rasterSrid);
            (await ReadMaxBandValueAsync(schemaName, result.Data)).Should().Be(SeededPixelValue);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_PolarStereographicBboxOverOtherPolarRaster_RendersPole()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedProjectedRasterAsync(schemaName, 3413, (-1000000d, 1000000d, CellSize: 500000d));

            var result = await RenderPngAsync(schemaName, [-2000000d, -2000000d, 2000000d, 2000000d], bboxSrid: 3995);

            result.Srid.Should().Be(3413);
            (await ReadBandOnePixelAsync(schemaName, result.Data, (17, 17))).Should().Be(SeededPixelValue);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_RasterCrsWithoutAreaOfUse_TransformsBboxCorners()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await fixture.ExecuteAsync(
                $"INSERT INTO spatial_ref_sys (srid, proj4text) VALUES ({SridWithoutAreaOfUse}, '+proj=utm +zone=32 +datum=WGS84 +units=m +no_defs') ON CONFLICT (srid) DO NOTHING;",
                schemaName);
            await SeedProjectedRasterAsync(schemaName, SridWithoutAreaOfUse, (400000d, 5200000d, CellSize: 50000d));

            var result = await RenderPngAsync(schemaName, [6d, 45d, 12d, 47d], bboxSrid: 4326);

            result.Srid.Should().Be(SridWithoutAreaOfUse);
            (await ReadMaxBandValueAsync(schemaName, result.Data)).Should().Be(SeededPixelValue);
        }
        finally
        {
            await fixture.ExecuteAsync($"DELETE FROM spatial_ref_sys WHERE srid = {SridWithoutAreaOfUse};", schemaName);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task SeedProjectedRasterAsync(string schemaName, int srid, (double Left, double Top, double CellSize) grid)
    {
        await CreateRasterTableAsync(schemaName);
        await fixture.ExecuteAsync(
            string.Create(
                CultureInfo.InvariantCulture,
                $"SELECT insert_raster_data({LayerId}, 'projected-{srid}', ST_AddBand(ST_MakeEmptyRaster(4, 4, {grid.Left}, {grid.Top}, {grid.CellSize}, -{grid.CellSize}, 0, 0, {srid}), '8BUI'::text, {SeededPixelValue}, 0));"),
            schemaName);
    }

    private Task<RasterResult> RenderPngAsync(string schemaName, double[] bbox, int bboxSrid)
        => CreateRenderer(schemaName).RenderCollectionMapAsync(
            LayerId,
            new MapRenderRequest { BoundingBox = bbox, BoundingBoxCrs = bboxSrid, Width = 32, Height = 32, Format = RasterFormat.PNG });
}
