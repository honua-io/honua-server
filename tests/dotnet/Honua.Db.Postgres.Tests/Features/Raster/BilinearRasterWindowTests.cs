// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class BilinearRasterWindowTests(PostgresFixture fixture)
{
    [IntegrationTheory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.0000000001, 0.0)]
    [InlineData(0.0, -0.0000000001)]
    public async Task TryCreate_FullCellBudget_OnlyExactSourceCentresFit(double west, double north)
    {
        const int size = 2048;
        var window = await CreateWindowAsync((west, north), size);

        if (west != 0 || north != 0)
        {
            window.Should().BeNull();
            return;
        }

        window.Should().NotBeNull();
        window!.Columns.Should().Equal(Enumerable.Range(0, size));
        window.Rows.Should().Equal(Enumerable.Range(0, size));
    }

    [IntegrationTest]
    public async Task Encode_AlignedIntegerBand_PreservesNoDataBlackAndMidpoints()
    {
        var window = await CreateWindowAsync((0, 0), 3);
        short[] cells = [-1, 0, 1, 3, 5, 255, 510, 511, -1];
        var png = window!.Encode(MemoryMarshal.AsBytes(cells.AsSpan()), (5, -1), default);

        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ARRAY(SELECT unnest(ST_DumpValues(r, 1, FALSE))::int),
                   ARRAY(SELECT unnest(ST_DumpValues(r, 2, FALSE))::int)
            FROM ST_FromGDALRaster(@data) r
            """;
        command.Parameters.AddWithValue("data", png);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetFieldValue<int[]>(0).Should().Equal(0, 0, 0, 2, 2, 128, 255, 255, 0);
        reader.GetFieldValue<int[]>(1).Should().Equal(0, 255, 255, 255, 255, 255, 255, 255, 0);
    }

    private async Task<BilinearRasterWindow?> CreateWindowAsync((double West, double North) origin, int size)
    {
        var (west, north) = origin;
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 0::float8, 0::float8, 1::float8, -1::float8, 4326, FALSE, NULL, NULL,
                   0::float8, 510::float8, FALSE
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return BilinearRasterWindow.TryCreate(reader, new NativeBlockWindow
        {
            West = west,
            North = north,
            East = west + size,
            South = north - size,
            Columns = size,
            Rows = size,
            Srid = 4326,
            Format = RasterFormat.PNG
        });
    }
}
