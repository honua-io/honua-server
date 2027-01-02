// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Raster;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests;

public sealed partial class DatabaseMigrationTests
{
    private const int LastRc2Migration = 237;

    private const string ProviderMigrationAddedAfterRc2 = "Honua.Postgres.Migrations.009_CreateRasterBlocks.sql";

    private static readonly string[] ConfiguredSchemaMigrations =
    [
        ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration,
        ServerCoreSchemaMigrations.Manifest.ConfiguredRegistryAdoptionMigration!,
        ServerCoreSchemaMigrations.Manifest.ConfiguredFeatureStoreAdoptionMigration!,
        ServerCoreSchemaMigrations.Manifest.ConfiguredFeatureStoreMetadataAdoptionMigration!,
        ServerCoreSchemaMigrations.Manifest.ConfiguredFeatureStoreGlobalIdSyncAdoptionMigration!
    ];

    private static PostgresSchemaUpgradeFloor UpgradeFloor => ServerCoreSchemaMigrations.Manifest.UpgradeFloor!;

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CanonicalRunner_DatabaseLastWrittenByRc2_IsRefusedUnchanged()
    {
        InstallSchema(LastRc2Migration, ProviderMigrationAddedAfterRc2);
        var journalBefore = await ReadJournalAsync();
        var runner = CreateUnattendedRunner();

        var plan = await runner.PlanMigrationsAsync(_connectionString, typeof(Program).Assembly);
        var run = await runner.RunMigrationsAsync(_connectionString, typeof(Program).Assembly);

        plan.Successful.Should().BeFalse();
        plan.Error.Should().BeOfType<DatabaseUpgradeNotSupportedException>();
        run.Successful.Should().BeFalse();
        run.Error.Should().BeOfType<DatabaseUpgradeNotSupportedException>();
        run.ErrorMessage.Should().StartWith(DatabaseUpgradeNotSupportedException.ErrorCode)
            .And.Contain(UpgradeFloor.Release).And.Contain("new, empty database");
        (await ReadJournalAsync()).Should().Equal(journalBefore, "a refused upgrade must not migrate anything");
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CanonicalRunner_DatabaseAtTheUpgradeFloor_IsUpgraded()
    {
        InstallSchema(MigrationReaderCompatibility.ReadSchemaNumber(UpgradeFloor.Migration)!.Value);

        var run = await CreateUnattendedRunner().RunMigrationsAsync(_connectionString, typeof(Program).Assembly);

        run.Successful.Should().BeTrue(run.ErrorMessage);
        run.AppliedScripts.Should().NotBeEmpty();
    }

    [IntegrationTheory]
    [InlineData]
    [InlineData("Honua.Postgres.Migrations.001_CreateRasterTables.sql")]
    [Operation(Operations.TestInfrastructure)]
    public async Task Preflight_DatabaseWithoutApplicationMigrations_IsCompatible(params string[] journal)
    {
        var result = await CheckDatabaseWithJournalAsync(journal);

        result.IsCompatible.Should().BeTrue(result.ErrorMessage);
        result.IsTransientFailure.Should().BeFalse();
        (result.Error is DatabaseUpgradeNotSupportedException).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Preflight_OlderHonuaDatabase_ReportsAnUnsupportedUpgrade()
    {
        var result = await CheckDatabaseWithJournalAsync("Honua.Server.Migrations.001_CreateHonuaSchema.sql");

        result.IsCompatible.Should().BeFalse(result.ErrorMessage);
        result.IsTransientFailure.Should().BeFalse();
        result.Error.Should().BeOfType<DatabaseUpgradeNotSupportedException>();
    }

    private async Task<DatabaseCompatibilityResult> CheckDatabaseWithJournalAsync(params string[] journal)
    {
        await using var connection = new Npgsql.NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var seed = connection.CreateCommand();
        seed.CommandText = """
            CREATE TABLE public.schema_versions (scriptname text NOT NULL);
            INSERT INTO public.schema_versions SELECT unnest(@journal);
            """;
        seed.Parameters.AddWithValue("journal", journal);
        await seed.ExecuteNonQueryAsync();
        var checker = new PostgresDatabaseCompatibilityChecker(
            NullLogger<PostgresDatabaseCompatibilityChecker>.Instance, verifyUpgradeSupported: UpgradeFloor.VerifyAsync);

        return await checker.CheckCompatibilityAsync(_connectionString);
    }

    // The certified installation applies reviewed contract migrations without an approval, so only the
    // upgrade floor stands between an older database and a migration.
    private static PostgresDatabaseMigrationRunner CreateUnattendedRunner()
        => new(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest),
            ServerCoreSchemaMigrations.Manifest,
            Options.Create(new MigrationSafetyOptions { ContractApplyPolicy = ContractApplyPolicy.Auto }));

    private void InstallSchema(int lastMigration, params string[] excludedMigrations)
    {
        var connectionString = PostgresDatabaseMigrationRunner.BuildMigrationConnectionString(_connectionString);
        var scripts = PostgresDatabaseMigrationRunner.BuildUpgrader(
                connectionString,
                typeof(Program).Assembly,
                "\"honua\"",
                includeRasterProviderMigrations: true,
                includeConfiguredSchemaAdoption: false,
                ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration)
            .GetScriptsToExecute()
            .Where(script => MigrationReaderCompatibility.ReadSchemaNumber(script.Name) <= lastMigration
                && !excludedMigrations.Contains(script.Name)
                && !ConfiguredSchemaMigrations.Contains(script.Name))
            .ToList();
        var order = scripts.Select((script, index) => (script.Name, index)).ToDictionary(entry => entry.Name, entry => entry.index);
        var builder = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .JournalToPostgresqlTable("public", "schema_versions")
            .WithScripts(scripts)
            .WithScriptNameComparer(Comparer<string>.Create((left, right) => order[left].CompareTo(order[right])))
            .WithVariable("HonuaSchema", "\"honua\"")
            .WithTransaction();
        foreach (var (name, body) in RasterSamplingSql.MigrationVariables())
        {
            builder = builder.WithVariable(name, body);
        }

        var installed = builder.Build().PerformUpgrade();
        installed.Successful.Should().BeTrue($"the older schema must install: {installed.Error}");
    }

    private async Task<List<string>> ReadJournalAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT scriptname FROM public.schema_versions ORDER BY schemaversionsid", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var scripts = new List<string>();
        while (await reader.ReadAsync())
        {
            scripts.Add(reader.GetString(0));
        }

        return scripts;
    }
}
