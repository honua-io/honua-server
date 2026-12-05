// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure.Caching;

[Collection("Database")]
public sealed class PostgresCachedPlanHealerIntegrationTests : IDisposable
{
    private readonly PostgresFixture _fixture;
    private readonly PreparedStatementCache _cache;

    public PostgresCachedPlanHealerIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
        _cache = new PreparedStatementCache(
            Options.Create(new QueryCacheOptions
            {
                MaxCachedStatements = 16,
                StatementLifetimeMinutes = 5,
                MinExecutionsForCaching = 2,
                EnableAutomaticCaching = true,
                EnablePerformanceLogging = false,
                CleanupIntervalMinutes = 1
            }),
            NullLogger<PreparedStatementCache>.Instance);
    }

    [IntegrationTest]
    public async Task ExecuteReaderAsync_AfterAlterTableColumnTypeChange_AutoHealsAndRecachesCleanly()
    {
        var tableName = CreateTableName("plan_heal_reader");
        var connectionString = BuildConnectionString(maxAutoPrepare: 0);
        await using var ddlConnection = await OpenConnectionAsync(connectionString);
        await CreateSeededTableAsync(ddlConnection, tableName, score: 42);

        try
        {
            await using var queryConnection = await OpenConnectionAsync(connectionString);
            var healContext = new CachedPlanHealContext(_cache, NullLogger.Instance);
            var readRequest = CreateSelectRequest(queryConnection, tableName, "integration_reader_test");

            await WarmupIntReaderAsync(readRequest, healContext, expectedScore: 42);
            _cache.GetStatistics().PreparedStatements.Should().BeGreaterThanOrEqualTo(1);
            _cache.GetStatistics().PlanInvalidationHeals.Should().Be(0);

            await ExecuteNonQueryAsync(ddlConnection, $"ALTER TABLE {tableName} ALTER COLUMN score TYPE text USING score::text;");

            var healedMetrics = 0L;
            using var listener = CreateHealCounterListener("integration_reader_test", () => Interlocked.Increment(ref healedMetrics));

            (await ReadStringScoreAsync(readRequest, healContext)).Should().Be("42");
            _cache.GetStatistics().PlanInvalidationHeals.Should().Be(1);
            Volatile.Read(ref healedMetrics).Should().Be(1);

            (await ReadStringScoreAsync(readRequest, healContext)).Should().Be("42");
            _cache.GetStatistics().PlanInvalidationHeals.Should().Be(1);
            _cache.GetStatistics().PreparedStatements.Should().BeGreaterThanOrEqualTo(1);
        }
        finally
        {
            await ExecuteNonQueryAsync(ddlConnection, $"DROP TABLE IF EXISTS {tableName};");
        }
    }

    [IntegrationTest]
    public async Task ExecuteScalarAsync_AfterAlterTableColumnTypeChange_AutoHealsTransparently()
    {
        var tableName = CreateTableName("plan_heal_scalar");
        var connectionString = BuildConnectionString(maxAutoPrepare: 0);
        await using var ddlConnection = await OpenConnectionAsync(connectionString);
        await CreateSeededTableAsync(ddlConnection, tableName, score: 99);

        try
        {
            await using var queryConnection = await OpenConnectionAsync(connectionString);
            var healContext = new CachedPlanHealContext(_cache, NullLogger.Instance);
            var readRequest = new CachedPlanReadRequest
            {
                Connection = queryConnection,
                Sql = $"SELECT score FROM {tableName} WHERE id = $1",
                ConfigureParameters = cmd => cmd.Parameters.AddWithValue(1),
                Operation = "integration_scalar_test"
            };

            for (var i = 0; i < 3; i++)
            {
                var value = await PostgresCachedPlanHealer.ExecuteScalarAsync(readRequest, healContext, CancellationToken.None);
                value.Should().Be(99);
            }

            await ExecuteNonQueryAsync(ddlConnection, $"ALTER TABLE {tableName} ALTER COLUMN score TYPE bigint;");

            var healedValue = await PostgresCachedPlanHealer.ExecuteScalarAsync(readRequest, healContext, CancellationToken.None);
            healedValue.Should().Be(99L);
            _cache.GetStatistics().PlanInvalidationHeals.Should().Be(1);
        }
        finally
        {
            await ExecuteNonQueryAsync(ddlConnection, $"DROP TABLE IF EXISTS {tableName};");
        }
    }

    [IntegrationTest]
    public async Task ExecuteReaderAsync_WithNpgsqlAutoPrepare_AfterAlterTable_AutoHealsTransparently()
    {
        var tableName = CreateTableName("plan_heal_auto");
        var connectionString = BuildConnectionString(maxAutoPrepare: 16);
        await using var ddlConnection = await OpenConnectionAsync(connectionString);
        await CreateSeededTableAsync(ddlConnection, tableName, score: 7);

        try
        {
            await using var queryConnection = await OpenConnectionAsync(connectionString);
            var healContext = new CachedPlanHealContext(StatementCache: null, NullLogger.Instance);
            var readRequest = CreateSelectRequest(queryConnection, tableName, "integration_autoprepare_test");

            await WarmupIntReaderAsync(readRequest, healContext, expectedScore: 7);
            await ExecuteNonQueryAsync(ddlConnection, $"ALTER TABLE {tableName} ALTER COLUMN score TYPE bigint;");

            var healedMetrics = 0L;
            using var listener = CreateHealCounterListener("integration_autoprepare_test", () => Interlocked.Increment(ref healedMetrics));

            await using var healed = await PostgresCachedPlanHealer.ExecuteReaderAsync(readRequest, healContext, CancellationToken.None);
            (await healed.Reader.ReadAsync()).Should().BeTrue();
            healed.Reader.GetInt64(1).Should().Be(7L);
            Volatile.Read(ref healedMetrics).Should().Be(1);
        }
        finally
        {
            await ExecuteNonQueryAsync(ddlConnection, $"DROP TABLE IF EXISTS {tableName};");
        }
    }

    public void Dispose() => _cache.Dispose();

    private string BuildConnectionString(int maxAutoPrepare)
        => new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Pooling = false,
            MaxAutoPrepare = maxAutoPrepare,
            AutoPrepareMinUsages = 2
        }.ConnectionString;

    private static string CreateTableName(string prefix)
        => $"{prefix}_{Guid.NewGuid().ToString("N")[..12]}";

    private static async Task<NpgsqlConnection> OpenConnectionAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static Task CreateSeededTableAsync(NpgsqlConnection connection, string tableName, int score)
        => ExecuteNonQueryAsync(
            connection,
            $"CREATE TABLE {tableName} (id integer PRIMARY KEY, score integer NOT NULL); " +
            $"INSERT INTO {tableName} (id, score) VALUES (1, {score});");

    private static CachedPlanReadRequest CreateSelectRequest(
        NpgsqlConnection connection,
        string tableName,
        string operation)
        => new()
        {
            Connection = connection,
            Sql = $"SELECT id, score FROM {tableName} WHERE id = $1",
            ConfigureParameters = cmd => cmd.Parameters.AddWithValue(1),
            Operation = operation
        };

    private static async Task WarmupIntReaderAsync(
        CachedPlanReadRequest readRequest,
        CachedPlanHealContext healContext,
        int expectedScore)
    {
        for (var i = 0; i < 3; i++)
        {
            await using var initial = await PostgresCachedPlanHealer.ExecuteReaderAsync(
                readRequest, healContext, CancellationToken.None);
            (await initial.Reader.ReadAsync()).Should().BeTrue();
            initial.Reader.GetInt32(1).Should().Be(expectedScore);
        }
    }

    private static async Task<string> ReadStringScoreAsync(
        CachedPlanReadRequest readRequest,
        CachedPlanHealContext healContext)
    {
        await using var owned = await PostgresCachedPlanHealer.ExecuteReaderAsync(
            readRequest, healContext, CancellationToken.None);
        (await owned.Reader.ReadAsync()).Should().BeTrue();
        return owned.Reader.GetString(1);
    }

    private static async Task ExecuteNonQueryAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static MeterListener CreateHealCounterListener(string expectedOperation, Action onMatched)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PostgresCachedPlanHealer.MeterName &&
                instrument.Name == PostgresCachedPlanHealer.HealCounterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            if (measurement > 0 && HasMatchingTags(tags, expectedOperation))
            {
                onMatched();
            }
        });
        listener.Start();
        return listener;
    }

    private static bool HasMatchingTags(ReadOnlySpan<KeyValuePair<string, object?>> tags, string expectedOperation)
    {
        var operationMatched = false;
        var outcomeMatched = false;
        foreach (var tag in tags)
        {
            operationMatched |= tag.Key == "operation" && string.Equals(tag.Value?.ToString(), expectedOperation, StringComparison.Ordinal);
            outcomeMatched |= tag.Key == "outcome" && string.Equals(tag.Value?.ToString(), "healed", StringComparison.Ordinal);
        }

        return operationMatched && outcomeMatched;
    }
}
