// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests;

public sealed partial class DatabaseMigrationTests
{
    private const string GlobalIdSnapshotDocument = """
        {
          "schemaVersion": "2.0.0-alpha.1",
          "apiVersion": "metadata.honua.io/v2alpha1",
          "revision": 1,
          "environment": "default",
          "resources": [
            {
              "metadata": { "id": "res-gid", "name": "res-gid" },
              "storageBindingIds": ["storage-gid"],
              "editing": { "globalIdField": "globalid" },
              "schemaFields": [{ "name": "globalid", "dataType": "string" }]
            }
          ],
          "storageBindings": [
            {
              "metadata": { "id": "storage-gid", "name": "storage-gid" },
              "resourceId": "res-gid",
              "connectionId": null,
              "storageType": "relational-table",
              "locator": "public.features",
              "storageLayerId": 1,
              "options": {
                "schemaName": "public",
                "tableName": "features",
                "attributesColumn": "attributes",
                "layerDiscriminatorColumn": "layer_id",
                "managedStore": "true"
              }
            }
          ]
        }
        """;

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CanonicalRunner_OnPopulatedDefaultSchema_RebindsGlobalIdSyncToConfiguredFeatureStore()
    {
        var baseline = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest), ServerCoreSchemaMigrations.Manifest);
        var installed = await baseline.RunMigrationsAsync(_connectionString, typeof(Program).Assembly);
        installed.Successful.Should().BeTrue(installed.ErrorMessage);

        await using var connection = new Npgsql.NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await SeedGlobalIdSnapshotAsync(connection);
        var legacyTable = (string)(await ScalarAsync(connection, SharedFeatureTablesSql))!;
        var legacySchema = legacyTable.Split('.')[0];
        var indexName = await GlobalIdIndexNameAsync(connection, 1, "globalid");
        await ScalarAsync(connection, $"""DROP INDEX IF EXISTS "{legacySchema}"."{indexName}";""");
        if (legacyTable == "public.features")
        {
            await ScalarAsync(connection,
                "CREATE VIEW honua.features AS SELECT 1 AS layer_id, jsonb_build_object() AS attributes;");
        }

        var configuration = ConfiguredRegistryConfiguration();
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration);
        var plan = await new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest,
            configuration: configuration).PlanMigrationsAsync(_connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeTrue(plan.ErrorMessage);
        configuration[MigrationSafetyOptions.ApproveContractMigrationsKey] = plan.ContractApprovalNonce;
        var upgrade = await new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest,
            configuration: configuration).RunMigrationsAsync(_connectionString, typeof(Program).Assembly);

        upgrade.Successful.Should().BeTrue(upgrade.Error?.ToString() ?? upgrade.ErrorMessage);

        var (fnSchema, fnDef) = await ReadGlobalIdSyncFunctionAsync(connection);
        fnDef.Should().Contain("custom_registry.features");
        fnDef.Should().NotContain("honua.features");
        await AssertGlobalIdIndexExistsAsync(connection, "custom_registry", 1, "globalid");

        await ScalarAsync(connection, $"""DROP INDEX custom_registry."{indexName}";""");
        if (legacyTable != "public.features")
        {
            await ScalarAsync(connection,
                "CREATE VIEW honua.features AS SELECT 1 AS layer_id, jsonb_build_object() AS attributes;");
        }
        await ScalarAsync(connection, $"SET search_path TO public; SELECT \"{fnSchema}\".sync_metadata_global_id_indexes();");
        await AssertGlobalIdIndexExistsAsync(connection, "custom_registry", 1, "globalid");
    }

    private static Task<object?> SeedGlobalIdSnapshotAsync(Npgsql.NpgsqlConnection connection)
        => ScalarAsync(connection, $"""
            INSERT INTO honua.metadata_v2_snapshots
                (environment, revision, schema_version, api_version, document, etag, generated_at)
            VALUES
                ('default', 1, '2.0.0-alpha.1', 'metadata.honua.io/v2alpha1', $doc${GlobalIdSnapshotDocument}$doc$::jsonb, '"etag-gid-1"', NOW());
            INSERT INTO honua.metadata_v2_current (environment, revision, etag)
            VALUES ('default', 1, '"etag-gid-1"');
            """);

    private static async Task<(string Schema, string Definition)> ReadGlobalIdSyncFunctionAsync(Npgsql.NpgsqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT n.nspname, pg_catalog.pg_get_functiondef(p.oid)
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname IN ('honua', 'custom_registry')
              AND p.proname = 'sync_metadata_global_id_indexes'
            LIMIT 1;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetString(0), reader.GetString(1));
    }

    private static async Task<string> GlobalIdIndexNameAsync(Npgsql.NpgsqlConnection connection, int layerId, string fieldName)
        => (string)(await ScalarAsync(connection,
            $"SELECT 'idx_features_gid_' || md5('{layerId}:{fieldName}');"))!;

    private static async Task AssertGlobalIdIndexExistsAsync(
        Npgsql.NpgsqlConnection connection, string schema, int layerId, string fieldName)
    {
        var indexName = await GlobalIdIndexNameAsync(connection, layerId, fieldName);
        var count = (long)(await ScalarAsync(connection, $"""
            SELECT count(*) FROM pg_indexes
            WHERE schemaname = '{schema}' AND tablename = 'features' AND indexname = '{indexName}';
            """) ?? 0L);
        count.Should().Be(1L, $"expected unique global-ID index {indexName} on {schema}.features");
    }
}
