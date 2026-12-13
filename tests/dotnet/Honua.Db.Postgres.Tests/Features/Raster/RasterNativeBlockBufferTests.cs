// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class RasterNativeBlockBufferTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task TryPlaceBlock_ShortReadAfterValidBlock_RejectsStaleBytesAndReturnsBothRentals()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 0::float8, 1::float8, 1::float8, -1::float8, 4326, FALSE, ARRAY[0::float8],
                   ST_AsBinary(ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326),
                                          '8BUI'::text, 7::float8, 0::float8))
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        var canvas = CreateCanvas(reader);
        var length = checked((int)reader.GetBytes(7, 0, null, 0, 0));
        var buffer = new byte[length + 16];
        var pool = Substitute.For<ArrayPool<byte>>();
        pool.Rent(length).Returns(buffer);

        RasterNativeBlockWindow.TryPlaceBlock(reader, canvas, pool).Should().BeTrue();
        pool.Received(1).Return(buffer);

        using var truncated = CreateReader(length);
        truncated.GetBytes(7, 0, buffer, 0, length).Returns(length - 1L);
        RasterNativeBlockWindow.TryPlaceBlock(truncated, canvas, pool).Should().BeFalse();
        pool.Received(2).Return(buffer);
    }

    [UnitTest]
    public void TryPlaceBlock_ReadThrows_ReturnsRentalAndPropagatesFailure()
    {
        var buffer = new byte[128];
        var pool = Substitute.For<ArrayPool<byte>>();
        pool.Rent(buffer.Length).Returns(buffer);
        using var reader = CreateReader(buffer.Length);
        reader.GetBytes(7, 0, buffer, 0, buffer.Length).Throws(new IOException());
        var canvas = CreateCanvas(reader);

        var read = () => RasterNativeBlockWindow.TryPlaceBlock(reader, canvas, pool);

        read.Should().ThrowExactly<IOException>();
        pool.Received(1).Return(buffer);
    }

    [UnitTheory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(512 * 1024 + 1L)]
    [InlineData(long.MaxValue)]
    public void TryPlaceBlock_InvalidLength_DeclinesWithoutRenting(long length)
    {
        var pool = Substitute.For<ArrayPool<byte>>();
        using var reader = CreateReader(length);

        RasterNativeBlockWindow.TryPlaceBlock(reader, CreateCanvas(reader), pool).Should().BeFalse();

        pool.DidNotReceive().Rent(Arg.Any<int>());
    }

    private static DbDataReader CreateReader(long length)
    {
        var reader = Substitute.For<DbDataReader>();
        reader.GetDouble(1).Returns(1);
        reader.GetDouble(2).Returns(1);
        reader.GetDouble(3).Returns(-1);
        reader.GetFieldValue<double?[]>(6).Returns(new double?[] { 0 });
        reader.GetBytes(7, 0, null, 0, 0).Returns(length);
        return reader;
    }

    private static RasterBlockCanvas CreateCanvas(DbDataReader reader)
        => RasterBlockCanvas.TryCreate(reader, new NativeBlockWindow
        {
            West = 0,
            South = 0,
            East = 1,
            North = 1,
            Columns = 1,
            Rows = 1,
            Srid = 4326,
            Format = RasterFormat.TIFF
        })!;
}
