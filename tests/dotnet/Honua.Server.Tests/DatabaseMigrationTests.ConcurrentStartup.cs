// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests;

public sealed partial class DatabaseMigrationTests
{
    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProductionMigrations_TwoTasksStartingTogether_ApplyOnceOnEmptyAndNothingOnMigrated()
    {
        var onEmpty = await RunTwoTasksTogetherAsync();
        onEmpty.Should().OnlyContain(result => result.Successful);
        onEmpty.Count(result => result.AppliedScripts.Count > 0).Should().Be(1,
            "the advisory lock lets one task apply the migrations and the other find them journaled");

        var onMigrated = await RunTwoTasksTogetherAsync();
        onMigrated.Should().OnlyContain(result => result.Successful && result.AppliedScripts.Count == 0);

        await using var connection = new Npgsql.NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var triggers = new Npgsql.NpgsqlCommand(
            """
            SELECT count(*) FROM pg_trigger trigger_row
            JOIN pg_class table_row ON table_row.oid = trigger_row.tgrelid
            JOIN pg_namespace schema_row ON schema_row.oid = table_row.relnamespace
            WHERE schema_row.nspname = 'honua'
              AND trigger_row.tgname = table_row.relname || '_configuration_generation'
              AND table_row.relname IN ('services', 'layers', 'service_layers', 'layer_fields')
            """,
            connection);
        ((long)(await triggers.ExecuteScalarAsync())!).Should().Be(4);
    }

    private Task<DatabaseMigrationResult[]> RunTwoTasksTogetherAsync()
        => Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            new PostgresDatabaseMigrationRunner(
                    new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest), ServerCoreSchemaMigrations.Manifest)
                .RunMigrationsAsync(_connectionString, typeof(Program).Assembly))));
}
