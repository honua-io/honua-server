// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure;

[Collection("Database")]
public sealed class PostgresTemplateDatabaseTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task MigratedDatabase_HasNoPendingMigration_AndPassesTheSchemaGuard()
    {
        var migrationsAssembly = typeof(TemplateMigrationManifest).Assembly;
        var manifest = TemplateMigrationManifest.Manifest;
        var guard = new PostgresCoreSchemaGuard(manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, manifest);
        var connectionString = await fixture.CreateMigratedDatabaseAsync(nameof(MigratedDatabase_HasNoPendingMigration_AndPassesTheSchemaGuard));
        try
        {
            var plan = await runner.PlanMigrationsAsync(connectionString, migrationsAssembly);

            plan.Successful.Should().BeTrue(plan.Error?.ToString() ?? plan.ErrorMessage);
            plan.PendingScripts.Should().BeEmpty("a migrated database is a clone of the template the production runner built");
            plan.JournalIsNonEmpty.Should().BeTrue();
            var verify = () => guard.VerifyAsync(connectionString);
            await verify.Should().NotThrowAsync();
        }
        finally
        {
            await fixture.DropDatabaseAsync(new NpgsqlConnectionStringBuilder(connectionString).Database!);
        }
    }

    [IntegrationTest]
    public async Task MigratedDatabases_AreIndependentClones()
    {
        var first = await fixture.CreateMigratedDatabaseAsync(nameof(MigratedDatabases_AreIndependentClones));
        var second = await fixture.CreateMigratedDatabaseAsync(nameof(MigratedDatabases_AreIndependentClones));
        try
        {
            await ExecuteAsync(first, "INSERT INTO honua.services (service_name) VALUES ('template-clone-probe');");

            (await CountProbeServicesAsync(first)).Should().Be(1);
            (await CountProbeServicesAsync(second)).Should().Be(0);
            (await CountProbeServicesAsync(fixture.ConnectionString)).Should().Be(0);
        }
        finally
        {
            await fixture.DropDatabaseAsync(new NpgsqlConnectionStringBuilder(first).Database!);
            await fixture.DropDatabaseAsync(new NpgsqlConnectionStringBuilder(second).Database!);
        }
    }

    private static async Task<long> CountProbeServicesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM honua.services WHERE service_name = 'template-clone-probe';", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
