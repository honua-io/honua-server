// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Observability;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Observability;

[Collection("Database")]
public sealed class PostgresRecentServerObservabilityStoreTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task ErrorsAndSlowQueries_PersistAcrossInstancesWithoutSqlColumn_AndPrune()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRecentServerObservabilityStoreTests));
        try
        {
            await ApplyMigrationAsync(schema);
            var provider = new PostgresOpsHealthRollupStoreTests.TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresRecentServerObservabilityStore(provider, schema);
            var now = new DateTimeOffset(2026, 12, 26, 6, 0, 0, TimeSpan.Zero);

            await store.AppendErrorsAsync([BuildError("server-a", "corr-1", now.AddMinutes(-2)), BuildError("server-b", "corr-2", now.AddMinutes(-1))]);
            await store.AppendSlowQueriesAsync([BuildSlowQuery(now.AddMinutes(-1)), BuildSlowQuery(now)]);

            var listed = await store.ListRecentErrorsAsync(10);
            AssertErrorFields(listed);
            var slowListed = await store.ListSlowQueriesAsync(1);
            slowListed.Should().ContainSingle();
            slowListed[0].RecordedAt.Should().Be(now);
            slowListed[0].QueryType.Should().Be("select_raw_geojson");
            slowListed[0].Service.Should().Be("parcels");
            slowListed[0].LayerIds.Should().Equal("7");
            await AssertSlowQueryRowAndSchemaAsync(schema);

            var removed = await store.PruneAsync(new RecentServerEventRetention { KeepSince = now.AddSeconds(-90), MaxRowsPerTable = 100 });
            removed.Should().Be(1);
            (await store.ListRecentErrorsAsync(10)).Select(item => item.CorrelationId).Should().Equal("corr-2");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static void AssertErrorFields(IReadOnlyList<RecentServerErrorRecord> listed)
    {
        listed.Select(item => item.CorrelationId).Should().Equal("corr-2", "corr-1");
        listed[0].InstanceId.Should().Be("server-b");
        listed[0].Protocol.Should().Be("FeatureServer");
        listed[0].Operation.Should().Be("query");
        listed[0].Service.Should().Be("parcels");
        listed[0].LayerIds.Should().Equal("7");
        listed[0].ExceptionType.Should().Be("System.InvalidOperationException");
    }

    private async Task AssertSlowQueryRowAndSchemaAsync(string schema)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var columnCmd = connection.CreateCommand();
        columnCmd.CommandText = $"""
            SELECT column_name
            FROM information_schema.columns
            WHERE table_schema = '{schema}' AND table_name = 'slow_database_queries'
            """;
        var columns = new List<string>();
        await using (var reader = await columnCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(0));
            }
        }

        columns.Should().Contain(["service", "layer_ids", "query_type", "duration_ms"]);
        columns.Should().NotContain(name => name.Contains("sql", StringComparison.OrdinalIgnoreCase));

        await using var rowCmd = connection.CreateCommand();
        rowCmd.CommandText = $"SELECT service, layer_ids FROM \"{schema}\".slow_database_queries";
        await using var rowReader = await rowCmd.ExecuteReaderAsync();
        (await rowReader.ReadAsync()).Should().BeTrue();
        rowReader.GetString(0).Should().Be("parcels");
        rowReader.GetFieldValue<string[]>(1).Should().Equal("7");
    }

    private async Task ApplyMigrationAsync(string schema)
    {
        var sql = (await File.ReadAllTextAsync(FindMigrationPath())).Replace("$HonuaSchema$", $"\"{schema}\"", StringComparison.Ordinal);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static string FindMigrationPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Join(current.FullName, "src", "Honua.Server", "Migrations", "300_CreateRecentServerEvents.sql");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Migration 300_CreateRecentServerEvents.sql could not be located.");
    }

    private static SlowDatabaseQueryRecord BuildSlowQuery(DateTimeOffset recordedAt)
        => new()
        {
            RecordedAt = recordedAt,
            EventId = Guid.NewGuid(),
            InstanceId = "server-a",
            QueryType = "select_raw_geojson",
            DurationMs = 1520.5,
            RowCount = 42,
            Protocol = "OgcFeatures",
            Service = "parcels",
            LayerIds = ["7"],
        };

    private static RecentServerErrorRecord BuildError(string instanceId, string correlationId, DateTimeOffset recordedAt)
        => new()
        {
            RecordedAt = recordedAt,
            EventId = Guid.NewGuid(),
            InstanceId = instanceId,
            CorrelationId = correlationId,
            Path = "/rest/services/parcels/FeatureServer/7/query",
            StatusCode = 500,
            Message = "Database error",
            ErrorType = "InvalidOperationException",
            RouteTemplate = "/rest/services/{service}/FeatureServer/{layerId}/query",
            Protocol = "FeatureServer",
            Operation = "query",
            Service = "parcels",
            LayerIds = ["7"],
            ExceptionType = "System.InvalidOperationException",
        };
}
