// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreStatisticsTests
{
    [IntegrationTheory]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, "permission denied for histogram")]
    [InlineData(PostgresErrorCodes.InternalError, "RASTER_histogram: Cannot deserialize raster")]
    public async Task GetHistogramsAsync_DatabaseError_PropagatesPostgresException(
        string sqlState,
        string message)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertGradientRasterAsync(schemaName);
            var store = CreateFaultingHistogramStore(schemaName, sqlState, message);

            var act = () => store.GetHistogramsAsync(LayerId, rasterId, bands: null, binCount: 8);

            var exception = await act.Should().ThrowAsync<PostgresException>();
            exception.Which.SqlState.Should().Be(sqlState);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, "permission denied for clipped histogram")]
    [InlineData(PostgresErrorCodes.InternalError, "RASTER_histogram: Cannot deserialize raster")]
    public async Task GetClippedHistogramsAsync_DatabaseError_PropagatesPostgresException(
        string sqlState,
        string message)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertGradientRasterAsync(schemaName);
            var clip = await MakeEnvelopeAsync(schemaName, 0, 0, 2, 2);
            var store = CreateFaultingHistogramStore(schemaName, sqlState, message);

            var act = () => store.GetClippedHistogramsAsync(LayerId, rasterId, clip, 4326, bands: null, binCount: 8);

            var exception = await act.Should().ThrowAsync<PostgresException>();
            exception.Which.SqlState.Should().Be(sqlState);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetHistogramsAndClippedHistograms_SingleValueRaster_CountsEveryPixelInOneBin()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var histograms = await ReadFullAndClippedHistogramAsync(schemaName, noDataValue: null);

            foreach (var histogram in histograms)
            {
                histogram.Min.Should().Be(7);
                histogram.Max.Should().Be(7);
                histogram.Counts.Should().Equal(4);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetHistogramsAndClippedHistograms_EveryPixelNoData_ReturnsAtMostOneBin()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var histograms = await ReadFullAndClippedHistogramAsync(schemaName, noDataValue: 7);

            histograms.Should().OnlyContain(histogram => histogram.Band == 1 && histogram.BinCount <= 1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<RasterHistogram[]> ReadFullAndClippedHistogramAsync(string schemaName, double? noDataValue)
    {
        var rasterId = await InsertSingleValueRasterAsync(schemaName, noDataValue);
        var clip = await MakeEnvelopeAsync(schemaName, 0, 0, 2, 2);
        var store = new PostgresRasterStore(
            new SingleConnectionTrackingProvider(fixture.DataSource),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

        var full = await store.GetHistogramsAsync(LayerId, rasterId, bands: null, binCount: 8);
        var clipped = await store.GetClippedHistogramsAsync(LayerId, rasterId, clip, 4326, bands: null, binCount: 8);
        return [full.Should().ContainSingle().Subject, clipped.Should().ContainSingle().Subject];
    }

    private async Task<long> InsertSingleValueRasterAsync(string schemaName, double? noDataValue)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId,
                'single-value',
                ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326), '8BUI'::text, 7, @noData),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.Add(new NpgsqlParameter("noData", NpgsqlTypes.NpgsqlDbType.Double) { Value = noDataValue is { } value ? value : DBNull.Value });
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private PostgresRasterStore CreateFaultingHistogramStore(string schemaName, string sqlState, string message)
    {
        var provider = new SingleConnectionTrackingProvider(
            fixture.DataSource,
            command => RewriteHistogramCommand(command, sqlState, message));
        return new PostgresRasterStore(
            provider,
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);
    }

    private static void RewriteHistogramCommand(DbCommand command, string sqlState, string message)
    {
        if (!command.CommandText.Contains("ST_Histogram(", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var escapedMessage = message.Replace("'", "''", StringComparison.Ordinal);
        command.Parameters.Clear();
        command.CommandText = $"DO $$ BEGIN RAISE EXCEPTION '{escapedMessage}' USING ERRCODE = '{sqlState}'; END $$;";
    }
}
