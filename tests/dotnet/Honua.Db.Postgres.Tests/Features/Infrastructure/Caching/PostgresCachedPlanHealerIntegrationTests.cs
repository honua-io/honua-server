// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.TestKit;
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

    [Fact]
    public async Task ExecuteReaderAsync_AfterAlterTableColumnTypeChange_AutoHealsAndRecachesCleanly()
    {
        var tableName = "plan_heal_reader_" + Guid.NewGuid().ToString("N")[..12];
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Pooling = false,
            MaxAutoPrepare = 0
        }.ConnectionString;

        await using var ddlConnection = new NpgsqlConnection(connectionString);
        await ddlConnection.OpenAsync();
        await ExecuteNonQueryAsync(
            ddlConnection,
            $"CREATE TABLE {tableName} (id integer PRIMARY KEY, score integer NOT NULL); " +
            $"INSERT INTO {tableName} (id, score) VALUES (1, 42);");

        try
        {
            await using var queryConnection = new NpgsqlConnection(connectionString);
            await queryConnection.OpenAsync();

            var sql = $"SELECT id, score FROM {tableName} WHERE id = $1";
            var healContext = new CachedPlanHealContext(_cache, NullLogger.Instance);
            var readRequest = new CachedPlanReadRequest(
                queryConnection,
                sql,
                cmd => cmd.Parameters.AddWithValue(1),
                Operation: "integration_reader_test");

            // Prime PreparedStatementCache (MinExecutionsForCaching = 2) and execute a prepared hit.
            for (var i = 0; i < 3; i++)
            {
                await using var initial = await PostgresCachedPlanHealer.ExecuteReaderAsync(
                    readRequest, healContext, CancellationToken.None);
                (await initial.Reader.ReadAsync()).Should().BeTrue();
                initial.Reader.GetInt32(1).Should().Be(42);
            }

            _cache.GetStatistics().PreparedStatements.Should().BeGreaterThanOrEqualTo(1);
            _cache.GetStatistics().PlanInvalidationHeals.Should().Be(0);

            // Change column type while the prepared statement is cached on queryConnection.
            await ExecuteNonQueryAsync(
                ddlConnection,
                $"ALTER TABLE {tableName} ALTER COLUMN score TYPE text USING score::text;");

            var healedMetrics = 0L;
            using var listener = CreateHealCounterListener("integration_reader_test", "healed", () => Interlocked.Increment(ref healedMetrics));

            // Next read hits PostgreSQL 0A000 and must auto-heal transparently.
            await using (var healed = await PostgresCachedPlanHealer.ExecuteReaderAsync(
                             readRequest, healContext, CancellationToken.None))
            {
                (await healed.Reader.ReadAsync()).Should().BeTrue();
                healed.Reader.GetString(1).Should().Be("42");
            }

            _cache.GetStatistics().PlanInvalidationHeals.Should().Be(1);
            Volatile.Read(ref healedMetrics).Should().Be(1);

            // Subsequent read re-prepares cleanly against the updated schema without another heal.
            await using (var afterHeal = await PostgresCachedPlanHealer.ExecuteReaderAsync(
                             readRequest, healContext, CancellationToken.None))
            {
                (await afterHeal.Reader.ReadAsync()).Should().BeTrue();
                afterHeal.Reader.GetString(1).Should().Be("42");
            }

            _cache.GetStatistics().PlanInvalidationHeals.Should().Be(1);
            _cache.GetStatistics().PreparedStatements.Should().BeGreaterThanOrEqualTo(1);
        }
        finally
        {
            await ExecuteNonQueryAsync(ddlConnection, $"DROP TABLE IF EXISTS {tableName};");
        }
    }

    [Fact]
    public async Task ExecuteScalarAsync_AfterAlterTableColumnTypeChange_AutoHealsTransparently()
    {
        var tableName = "plan_heal_scalar_" + Guid.NewGuid().ToString("N")[..12];
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Pooling = false,
            MaxAutoPrepare = 0
        }.ConnectionString;

        await using var ddlConnection = new NpgsqlConnection(connectionString);
        await ddlConnection.OpenAsync();
        await ExecuteNonQueryAsync(
            ddlConnection,
            $"CREATE TABLE {tableName} (id integer PRIMARY KEY, score integer NOT NULL); " +
            $"INSERT INTO {tableName} (id, score) VALUES (1, 99);");

        try
        {
            await using var queryConnection = new NpgsqlConnection(connectionString);
            await queryConnection.OpenAsync();

            var sql = $"SELECT score FROM {tableName} WHERE id = $1";
            var healContext = new CachedPlanHealContext(_cache, NullLogger.Instance);
            var readRequest = new CachedPlanReadRequest(
                queryConnection,
                sql,
                cmd => cmd.Parameters.AddWithValue(1),
                Operation: "integration_scalar_test");

            for (var i = 0; i < 3; i++)
            {
                var value = await PostgresCachedPlanHealer.ExecuteScalarAsync(
                    readRequest, healContext, CancellationToken.None);
                value.Should().Be(99);
            }

            await ExecuteNonQueryAsync(
                ddlConnection,
                $"ALTER TABLE {tableName} ALTER COLUMN score TYPE bigint;");

            var healedValue = await PostgresCachedPlanHealer.ExecuteScalarAsync(
                readRequest, healContext, CancellationToken.None);

            healedValue.Should().Be(99L);
            _cache.GetStatistics().PlanInvalidationHeals.Should().Be(1);
        }
        finally
        {
            await ExecuteNonQueryAsync(ddlConnection, $"DROP TABLE IF EXISTS {tableName};");
        }
    }

    [Fact]
    public async Task ExecuteReaderAsync_WithNpgsqlAutoPrepare_AfterAlterTable_AutoHealsTransparently()
    {
        var tableName = "plan_heal_auto_" + Guid.NewGuid().ToString("N")[..12];
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Pooling = false,
            MaxAutoPrepare = 16,
            AutoPrepareMinUsages = 2
        }.ConnectionString;

        await using var ddlConnection = new NpgsqlConnection(connectionString);
        await ddlConnection.OpenAsync();
        await ExecuteNonQueryAsync(
            ddlConnection,
            $"CREATE TABLE {tableName} (id integer PRIMARY KEY, score integer NOT NULL); " +
            $"INSERT INTO {tableName} (id, score) VALUES (1, 7);");

        try
        {
            await using var queryConnection = new NpgsqlConnection(connectionString);
            await queryConnection.OpenAsync();

            var sql = $"SELECT id, score FROM {tableName} WHERE id = $1";
            var healContext = new CachedPlanHealContext(StatementCache: null, NullLogger.Instance);
            var readRequest = new CachedPlanReadRequest(
                queryConnection,
                sql,
                cmd => cmd.Parameters.AddWithValue(1),
                Operation: "integration_autoprepare_test");

            for (var i = 0; i < 3; i++)
            {
                await using var initial = await PostgresCachedPlanHealer.ExecuteReaderAsync(
                    readRequest, healContext, CancellationToken.None);
                (await initial.Reader.ReadAsync()).Should().BeTrue();
                initial.Reader.GetInt32(1).Should().Be(7);
            }

            await ExecuteNonQueryAsync(
                ddlConnection,
                $"ALTER TABLE {tableName} ALTER COLUMN score TYPE bigint;");

            var healedMetrics = 0L;
            using var listener = CreateHealCounterListener("integration_autoprepare_test", "healed", () => Interlocked.Increment(ref healedMetrics));

            await using var healed = await PostgresCachedPlanHealer.ExecuteReaderAsync(
                readRequest, healContext, CancellationToken.None);
            (await healed.Reader.ReadAsync()).Should().BeTrue();
            healed.Reader.GetInt64(1).Should().Be(7L);
            Volatile.Read(ref healedMetrics).Should().Be(1);
        }
        finally
        {
            await ExecuteNonQueryAsync(ddlConnection, $"DROP TABLE IF EXISTS {tableName};");
        }
    }

    public void Dispose()
    {
        _cache.Dispose();
    }

    private static async Task ExecuteNonQueryAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static MeterListener CreateHealCounterListener(string expectedOperation, string expectedOutcome, Action onMatched)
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
            string? operation = null;
            string? outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "operation")
                {
                    operation = tag.Value?.ToString();
                }
                else if (tag.Key == "outcome")
                {
                    outcome = tag.Value?.ToString();
                }
            }

            if (measurement > 0 &&
                string.Equals(operation, expectedOperation, StringComparison.Ordinal) &&
                string.Equals(outcome, expectedOutcome, StringComparison.Ordinal))
            {
                onMatched();
            }
        });
        listener.Start();
        return listener;
    }
}
