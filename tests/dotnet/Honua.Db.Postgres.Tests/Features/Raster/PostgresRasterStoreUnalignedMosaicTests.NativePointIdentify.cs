// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

// A point without a spatial reference is read in the raster's own CRS, by selection and by sampling alike.
public sealed partial class PostgresRasterStoreUnalignedMosaicTests
{
    private const double UtmPixelValue = 42;

    [IntegrationTest]
    public async Task Identify_ProjectedRasterPointWithoutSrid_SamplesThePixelUnderTheNativePoint()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasterId = await InsertUtmRasterAsync(schemaName);
            var store = CreateStore(schemaName);

            var single = await store.IdentifyAsync(LayerId, rasterId, 500_005, 4_199_995);
            var mosaic = await store.IdentifyMosaicAsync(LayerId, [rasterId], RasterMergeStrategy.Newest, 500_005, 4_199_995);

            Band1(single).Should().Be(UtmPixelValue);
            single.Srid.Should().Be(26910);
            Band1(mosaic).Should().Be(UtmPixelValue);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<long> InsertUtmRasterAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId,
                'utm',
                ST_AddBand(
                    ST_MakeEmptyRaster(2, 2, 500000, 4200000, 10, -10, 0, 0, 26910),
                    '32BF'::text, @value, -9999::double precision),
                NULL,
                now(),
                FALSE,
                now());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("value", UtmPixelValue);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
