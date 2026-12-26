// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Server.Hosting;
using Honua.Server.Hosting.MigrateOnly;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Honua.Server.Tests.Hosting;

[Protocol(TestProtocols.Infrastructure)]
public sealed class SchemaFloorRefusalExitTests
{
    private const string PostgisImage = PostgresFixture.DefaultImage;
    private const string TestRunIdEnv = "HONUA_TEST_RUN_ID";

    private static readonly string[] InheritedKeysToRemove =
    [
        "HONUA_APPROVE_CONTRACT_MIGRATIONS",
        "HONUA_SKIP_MIGRATIONS",
        "Operations__SecretChannel__KeyRingProvider",
        "HONUA_REGISTER_TEST_INFRASTRUCTURE",
        "HONUA_TEST_SCHEMA_HEADERS",
        "HONUA_DB_DEGRADED_START"
    ];

    private const string OlderJournalScript = "Honua.Server.Migrations.091_RenormalizeGeocodeReferenceSearchText.sql";

    private static readonly string[] UpgradableJournal =
        [OlderJournalScript, ServerCoreSchemaMigrations.Manifest.UpgradeFloor!.Migration];

    [IntegrationTheory]
    [InlineData("Production", "false")]
    [InlineData("Production", "true")]
    [InlineData("Development", "true")]
    [Operation(Operations.ContractTesting)]
    public async Task Startup_DatabaseOlderThanTheUpgradeFloor_RefusesTheUpgradeBeforeCheckingItsKeys(
        string environment, string skipMigrations)
    {
        await using var container = CreateDatabaseContainer();
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await SeedUnmatchedRasterBaselineAsync(connectionString, [OlderJournalScript]);
        var start = RefusedBootRun.ProductionServer(connectionString, InheritedKeysToRemove);
        RefusedBootRun.ConfigureManagedKeys(start);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        start.Environment["HONUA_SKIP_MIGRATIONS"] = skipMigrations;
        start.Environment["HONUA_ADMIN_PASSWORD"] = "SchemaFloor-Refusal-1a";

        var run = await RefusedBootRun.RunAsync(start, TimeSpan.FromMinutes(4));

        run.Exited.Should().BeTrue("a refused boot must exit instead of serving. Output tail: {0}", run.Tail);
        run.ExitCode.Should().Be(GatedBootShutdown.RefusalExitCode, run.Tail);
        run.Output.Should().Contain(DatabaseUpgradeNotSupportedException.ErrorCode);
        run.Output.Should().NotContain("Managed-key startup validation", "an older database holds keys this release cannot read");
        run.Output.Should().NotContain("Now listening on:", "a refused boot must never start serving");
        await AssertJournalUnchangedAsync(connectionString, [OlderJournalScript]);
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task MigrateOnly_DatabaseOlderThanTheUpgradeFloor_ReportsAnIncompatibleDatabase()
    {
        await using var container = CreateDatabaseContainer();
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await SeedUnmatchedRasterBaselineAsync(connectionString, [OlderJournalScript]);
        var start = RefusedBootRun.ProductionServer(connectionString, InheritedKeysToRemove);
        RefusedBootRun.ConfigureManagedKeys(start);
        start.Environment["HONUA_MIGRATE_ONLY"] = "true";

        var run = await RefusedBootRun.RunAsync(start, TimeSpan.FromMinutes(4));

        run.ExitCode.Should().Be(MigrateOnlyOutcome.DatabaseIncompatible.ExitCode, run.Tail);
        run.Output.Should().Contain("database-incompatible").And.Contain(DatabaseUpgradeNotSupportedException.ErrorCode);
        run.Output.Should().NotContain("PostGIS preflight failed", "the extension is not what is wrong");
        await AssertJournalUnchangedAsync(connectionString, [OlderJournalScript]);
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task SkipMigrations_UnmatchedRasterBaseline_ExitsWithRefusalInsteadOfAborting()
    {
        await using var container = CreateDatabaseContainer();
        await container.StartAsync();

        var connectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Timeout = 60,
            CommandTimeout = 120
        }.ConnectionString;
        await SeedUnmatchedRasterBaselineAsync(connectionString, UpgradableJournal);

        await using var kms = await TestAwsKmsContainer.StartForHostAsync();
        var start = RefusedBootRun.ProductionServer(connectionString, InheritedKeysToRemove);
        RefusedBootRun.ConfigureManagedKeys(start, kms);
        start.Environment["HONUA_SKIP_MIGRATIONS"] = "true";
        // Lambda turns degraded start on. SchemaExistsWithoutJournal must still refuse, not degrade
        // and not abort.
        start.Environment["AWS_LAMBDA_FUNCTION_NAME"] = "honua-schema-floor";
        start.Environment["HONUA_ADMIN_PASSWORD"] = "SchemaFloor-Refusal-1a";

        var run = await RefusedBootRun.RunAsync(start, TimeSpan.FromMinutes(4));
        AssertRefused(run);
        await AssertJournalUnchangedAsync(connectionString, UpgradableJournal);
    }

    private static PostgreSqlContainer CreateDatabaseContainer()
        => new PostgreSqlBuilder()
            .WithImage(PostgisImage)
            .WithDatabase("honua_schema_floor")
            .WithUsername("postgres")
            .WithPassword("schema_floor_password")
            .WithLabel("honua.test.owner", "honua-server")
            .WithLabel("honua.test.run_id", Environment.GetEnvironmentVariable(TestRunIdEnv) ?? "manual")
            .Build();

    private static void AssertRefused(RefusedBootRun run)
    {
        run.Exited.Should().BeTrue("a refused boot must exit instead of serving. Output tail:{0}{1}", Environment.NewLine, run.Tail);
        run.ExitCode.Should().Be(
            GatedBootShutdown.RefusalExitCode,
            "an unmatched raster baseline must exit {0}, not abort or signal (observed {1}). Output tail:{2}{3}",
            GatedBootShutdown.RefusalExitCode,
            run.ExitCode,
            Environment.NewLine,
            run.Tail);
        run.Output.Should().Contain("SchemaExistsWithoutJournal");
        run.Output.Should().Contain("Honua.Postgres.Migrations.001_CreateRasterTables.sql");
        run.Output.Should().NotContain("Unhandled exception", "the floor refusal must be handled by the entry point");
        run.Output.Should().NotContain("Now listening on:", "a refused boot must never start serving");
    }

    private static async Task SeedUnmatchedRasterBaselineAsync(string connectionString, string[] journal)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE SCHEMA IF NOT EXISTS honua;
            CREATE TABLE honua.raster_data (id integer);
            CREATE TABLE public.schema_versions (
                schemaversionsid serial NOT NULL,
                scriptname character varying(255) NOT NULL,
                applied timestamp without time zone NOT NULL,
                CONSTRAINT schemaversions_pk PRIMARY KEY (schemaversionsid)
            );
            INSERT INTO public.schema_versions (scriptname, applied)
            SELECT unnest(@journal), NOW();
            """,
            connection);
        command.Parameters.AddWithValue("journal", journal);
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertJournalUnchangedAsync(string connectionString, string[] journal)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT scriptname FROM public.schema_versions ORDER BY schemaversionsid;",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        var scripts = new List<string>();
        while (await reader.ReadAsync())
        {
            scripts.Add(reader.GetString(0));
        }

        scripts.Should().Equal(journal, because: "a refused boot must leave the migration journal unchanged");
    }
}
