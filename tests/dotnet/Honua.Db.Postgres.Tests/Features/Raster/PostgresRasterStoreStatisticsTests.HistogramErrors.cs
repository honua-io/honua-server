// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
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
    [InlineData(PostgresErrorCodes.InternalError, "simulated non-histogram internal database error")]
    public async Task GetHistogramsAsync_NonUniformDatabaseError_PropagatesPostgresException(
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
    [InlineData(PostgresErrorCodes.InternalError, "simulated clipped histogram internal failure")]
    public async Task GetClippedHistogramsAsync_NonUniformDatabaseError_PropagatesPostgresException(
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
    public async Task GetHistogramsAndClippedHistograms_WhenPostGisHistogramReportsMissingBand_ReturnsEmptyHistogram()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertGradientRasterAsync(schemaName);
            var clip = await MakeEnvelopeAsync(schemaName, 0, 0, 2, 2);
            var store = CreateFaultingHistogramStore(
                schemaName,
                PostgresErrorCodes.InternalError,
                "RASTER_histogram: Could not find raster band of index 1");

            var single = await store.GetHistogramsAsync(LayerId, rasterId, bands: null, binCount: 8);
            single.Should().ContainSingle();
            single[0].BinCount.Should().Be(0);
            single[0].Min.Should().Be(0);
            single[0].Max.Should().Be(0);
            single[0].Counts.Should().BeEmpty();

            var clipped = await store.GetClippedHistogramsAsync(LayerId, rasterId, clip, 4326, bands: null, binCount: 8);
            clipped.Should().ContainSingle();
            clipped[0].BinCount.Should().Be(0);
            clipped[0].Min.Should().Be(0);
            clipped[0].Max.Should().Be(0);
            clipped[0].Counts.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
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
