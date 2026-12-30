// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Db.Postgres.Features.Authorization;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Authorization;

public sealed partial class PostgresRoleStoreTests
{
    private const string RecoveryMigrationScriptName =
        "Honua.Server.Migrations.308_EnsureHonuaRbacRoleTombstones.sql";

    [IntegrationTest]
    public async Task RunMigrationsAsync_CustomDatabaseSchema_AddsDeletedAtToHonuaRbacRolesAndServesRoleStore()
    {
        const string customSchema = "custom_meta";
        var connectionString = await fixture.CreateIsolatedDatabaseAsync(nameof(PostgresRoleStoreTests));
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        try
        {
            var runner = CreateCustomSchemaMigrationRunner(customSchema);
            var result = await runner.RunMigrationsAsync(
                connectionString,
                typeof(TemplateMigrationManifest).Assembly);

            result.Successful.Should().BeTrue(result.Error?.ToString() ?? result.ErrorMessage);
            await AssertHonuaRbacRoleTombstonesPresentAsync(connectionString);
            await AssertCustomSchemaRoleStoreQueriesSucceedAsync(connectionString, customSchema);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    [IntegrationTest]
    public async Task RunMigrationsAsync_AlreadyJournaledCustomDatabaseSchema_RecoversMissingRbacRoleDeletedAt()
    {
        const string customSchema = "custom_meta";
        var connectionString = await fixture.CreateIsolatedDatabaseAsync(nameof(PostgresRoleStoreTests));
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        try
        {
            var runner = CreateCustomSchemaMigrationRunner(customSchema);
            var initial = await runner.RunMigrationsAsync(
                connectionString,
                typeof(TemplateMigrationManifest).Assembly);
            initial.Successful.Should().BeTrue(initial.Error?.ToString() ?? initial.ErrorMessage);

            await SimulatePreFixJournaledCustomSchemaAsync(connectionString);

            var upgrade = await runner.RunMigrationsAsync(
                connectionString,
                typeof(TemplateMigrationManifest).Assembly);

            upgrade.Successful.Should().BeTrue(upgrade.Error?.ToString() ?? upgrade.ErrorMessage);
            upgrade.AppliedScripts.Should().ContainSingle(script => script == RecoveryMigrationScriptName);
            await AssertHonuaRbacRoleTombstonesPresentAsync(connectionString);
            await AssertCustomSchemaRoleStoreQueriesSucceedAsync(connectionString, customSchema);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private static PostgresDatabaseMigrationRunner CreateCustomSchemaMigrationRunner(string customSchema)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Schema"] = customSchema,
            })
            .Build();
        var guard = new PostgresCoreSchemaGuard(TemplateMigrationManifest.Manifest, configuration);
        return new PostgresDatabaseMigrationRunner(
            guard,
            TemplateMigrationManifest.Manifest,
            configuration: configuration);
    }

    private static async Task SimulatePreFixJournaledCustomSchemaAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DROP INDEX IF EXISTS honua.idx_rbac_roles_active_name;
            ALTER TABLE honua.rbac_roles DROP COLUMN IF EXISTS deleted_at;
            DELETE FROM public.schema_versions WHERE scriptname = @script_name;
            """;
        command.Parameters.AddWithValue("script_name", RecoveryMigrationScriptName);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertHonuaRbacRoleTombstonesPresentAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        (await CountRowsAsync(connection, """
            SELECT count(*)
            FROM information_schema.columns
            WHERE table_schema = 'honua'
              AND table_name = 'rbac_roles'
              AND column_name = 'deleted_at'
            """)).Should().Be(1L);

        (await CountRowsAsync(connection, """
            SELECT count(*)
            FROM pg_catalog.pg_indexes
            WHERE schemaname = 'honua'
              AND tablename = 'rbac_roles'
              AND indexname = 'idx_rbac_roles_active_name'
            """)).Should().Be(1L);
    }

    private static async Task AssertCustomSchemaRoleStoreQueriesSucceedAsync(
        string connectionString,
        string customSchema)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var store = new PostgresRoleStore(
            new TestConnectionProvider(dataSource, customSchema),
            schemaName: customSchema,
            residentSchemaName: PostgresSchemaConfiguration.DefaultMetadataSchema);

        var roles = await store.ListRolesAsync();
        roles.Select(role => role.Name).Should().Contain(["admin", "editor", "viewer"]);

        var effective = await store.GetEffectivePermissionsAsync("user-1", ["viewer"]);
        effective.Permissions.Select(permission => permission.Operation)
            .Should().Contain(["query", "metadata"]);
    }

    private static async Task<long> CountRowsAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
