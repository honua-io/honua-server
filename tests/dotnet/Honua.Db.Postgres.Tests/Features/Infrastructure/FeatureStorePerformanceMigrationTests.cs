// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp.Engine;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure;

[Collection("Database")]
public sealed class FeatureStorePerformanceMigrationTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task Render_PerformanceIndexesWithStatementStatistics_PreservesSlowQueryViewColumns()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync(nameof(FeatureStorePerformanceMigrationTests));
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, await RenderAsync("001_CreateHonuaSchema.sql"));
            var indexes = await RenderAsync("018_AddPerformanceIndexes.sql");
            await ExecuteAsync(connection, indexes);
            (await GetViewColumnsAsync(connection)).Should().BeNull();

            await ExecuteAsync(connection, "CREATE EXTENSION pg_stat_statements VERSION '1.7';");
            await ExecuteAsync(connection, indexes);
            (await GetViewColumnsAsync(connection)).Should().Be(ExpectedColumns);

            await ExecuteAsync(connection, """
                DROP VIEW honua.slow_feature_queries;
                ALTER EXTENSION pg_stat_statements UPDATE;
                """);
            await ExecuteAsync(connection, indexes);
            (await GetViewColumnsAsync(connection)).Should().Be(ExpectedColumns);

            await ExecuteAsync(connection, """
                DROP VIEW honua.slow_feature_queries;
                CREATE SCHEMA "Monitoring Data";
                ALTER EXTENSION pg_stat_statements SET SCHEMA "Monitoring Data";
                """);
            await ExecuteAsync(connection, indexes);
            (await GetViewColumnsAsync(connection)).Should().Be(ExpectedColumns);
        }
        finally
        {
            await fixture.DropDatabaseAsync(new NpgsqlConnectionStringBuilder(connectionString).Database!);
        }
    }

    private const string ExpectedColumns = "query,calls,total_time,mean_time,stddev_time,rows,hit_percent";

    private static async Task<string> RenderAsync(string name)
    {
        var path = Path.Join(AppContext.BaseDirectory, "Migrations", name);
        var sql = await File.ReadAllTextAsync(path);
        return FeatureStoreSchemaScriptProvider.Render(new SqlScript($"Honua.Server.Migrations.{name}", sql)).Contents;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> GetViewColumnsAsync(NpgsqlConnection connection)
    {
        // Reading the view itself requires shared_preload_libraries on the fixture.
        await using var command = new NpgsqlCommand("""
            SELECT string_agg(attname, ',' ORDER BY attnum)
            FROM pg_catalog.pg_attribute
            WHERE attrelid = pg_catalog.to_regclass('honua.slow_feature_queries')
              AND attnum > 0 AND NOT attisdropped
            """, connection);
        return await command.ExecuteScalarAsync() as string;
    }
}
