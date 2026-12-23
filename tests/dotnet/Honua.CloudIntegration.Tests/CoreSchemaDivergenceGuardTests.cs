// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using DbUp.Engine;
using DbUp.ScriptProviders;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.FileStorage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Features.Raster;
using Honua.Db.Postgres.Features.SensorThings;
using Honua.Server.Startup;
using Honua.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Honua.CloudIntegration.Tests;

[Trait(CloudIntegrationTraits.Category, CloudIntegrationTraits.LocalSubstrate)]
public sealed partial class CoreSchemaDivergenceGuardTests(LocalSubstratePostgresFixture postgres)
    : IClassFixture<LocalSubstratePostgresFixture>
{
    private const long LegacyThingId = 9201;
    private const long ConfiguredThingId = 9202;
    private const string DropLegacyRasterTablesSql =
        "DROP TABLE IF EXISTS honua.raster_blocks, honua.raster_layer_statistics, honua.raster_sensor_metadata, " +
        "honua.raster_footprints, honua.raster_overviews, honua.raster_tiles, honua.raster_statistics, honua.raster_data CASCADE;";

    public static TheoryData<string, int, int, string, DatabaseSchemaFloorFailureKind> DivergenceCases =>
        new()
        {
            {
                """
                CREATE SCHEMA honua;
                CREATE TABLE public.schema_versions (scriptname text NOT NULL);
                CREATE TABLE honua.raster_layer_statistics (layer_id integer NOT NULL);
                """,
                (int)DatabaseSchemaRequirement.RasterLayerStatistics,
                (int)StoreOperation.RasterStatisticsRead,
                PostgresCoreSchemaGuard.RasterLayerStatisticsMigration,
                DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
            },
            {
                """
                CREATE SCHEMA honua;
                CREATE TABLE public.schema_versions (scriptname text NOT NULL);
                CREATE TABLE honua.metadata_v2_snapshots (environment text NOT NULL);
                """,
                (int)DatabaseSchemaRequirement.MetadataV2Snapshot,
                (int)StoreOperation.MetadataRead,
                ServerCoreSchemaMigrations.Manifest.MetadataV2SnapshotMigration,
                DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
            },
            {
                $$"""
                CREATE SCHEMA honua;
                CREATE TABLE public.schema_versions (scriptname text NOT NULL);
                CREATE TABLE honua.raster_data (raster text NOT NULL);
                INSERT INTO public.schema_versions (scriptname)
                VALUES ('Honua.Server.Migrations.055_SetRasterDataExternalStorage.sql'),
                    ('{{ServerCoreSchemaMigrations.Manifest.UpgradeFloor!.Migration}}');
                """,
                (int)DatabaseSchemaRequirement.RasterExternalStorage,
                (int)StoreOperation.RasterImportWrite,
                ServerCoreSchemaMigrations.Manifest.RasterExternalStorageMigration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema
            },
            {
                """
                CREATE SCHEMA honua;
                CREATE TABLE public.schema_versions (scriptname text NOT NULL);
                CREATE TABLE honua.sta_thing (id bigint NOT NULL);
                """,
                (int)DatabaseSchemaRequirement.SensorThings,
                (int)StoreOperation.SensorThingsRead,
                ServerCoreSchemaMigrations.Manifest.SensorThingsMigration,
                DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
            },
            {
                """
                CREATE SCHEMA honua;
                CREATE TABLE public.schema_versions (scriptname text NOT NULL);
                CREATE TABLE honua.metadata_v2_release_packages (package_id uuid NOT NULL);
                """,
                (int)DatabaseSchemaRequirement.MetadataV2ReleasePackages,
                (int)StoreOperation.MetadataReleasePackageRead,
                ServerCoreSchemaMigrations.Manifest.MetadataV2ReleasePackagesMigration,
                DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
            },
        };

    [SkippableTheory]
    [MemberData(nameof(DivergenceCases))]
    public async Task Guard_WhenJournalAndPhysicalSchemaDiverge_FailsClosedWithoutMutation(
        string arrangeSql,
        int requirementValue,
        int storeOperationValue,
        string expectedMigration,
        DatabaseSchemaFloorFailureKind expectedFailureKind)
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the schema-divergence lane.");

        var requirement = (DatabaseSchemaRequirement)requirementValue;
        var storeOperation = (StoreOperation)storeOperationValue;
        var connectionString = await postgres.CreateFreshDatabaseAsync(
            enablePostGisRaster: storeOperation == StoreOperation.RasterImportWrite);
        await ExecuteAsync(connectionString, arrangeSql);
        var before = await CaptureStateAsync(connectionString);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Schema"] = "honua" })
            .Build();
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration);

        // Upgrade/preflight receipt: planning cannot report a usable migration plan over a
        // journal/schema mismatch, and the typed cause remains available to the caller.
        var runner = new PostgresDatabaseMigrationRunner(
            guard,
            ServerCoreSchemaMigrations.Manifest,
            configuration: configuration);
        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeFalse("upgrade preflight must reject divergent schema state");
        plan.Error.Should().BeOfType<DatabaseSchemaFloorException>();

        // Runtime receipt: exercise the ordinary production read/write entry point that used
        // to replay this migration fragment. The store must surface the same typed terminal
        // error rather than reaching its former CREATE/ALTER fallback.
        var act = () => ExecuteOrdinaryStoreOperationAsync(connectionString, guard, storeOperation);
        var exception = await act.Should().ThrowAsync<DatabaseSchemaFloorException>();
        exception.Which.MigrationScript.Should().Be(expectedMigration);
        exception.Which.FailureKind.Should().Be(expectedFailureKind);

        // Pin the requirement mapping as well as the store wiring.
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            var verify = () => guard.VerifyRequirementAsync(connection, requirement);
            await verify.Should().ThrowAsync<DatabaseSchemaFloorException>();
        }

        var after = await CaptureStateAsync(connectionString);
        after.Should().Be(before, "fail-closed verification must not repair schema or advance readiness/journal state");
    }

    [SkippableFact]
    public async Task CanonicalRunner_WhenJournalTableIsMissingButGuardedSchemaExists_FailsClosed()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the schema-divergence lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest),
            ServerCoreSchemaMigrations.Manifest);
        var baseline = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        baseline.Successful.Should().BeTrue($"the test requires a canonical schema baseline. Error: {baseline.ErrorMessage}");

        await ExecuteAsync(connectionString, "DROP TABLE public.schema_versions;");

        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeFalse("a missing journal over physical guarded schema must fail preflight");
        plan.Error.Should().BeOfType<DatabaseSchemaFloorException>();

        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        result.Successful.Should().BeFalse("migration execution must not replay scripts over an unjournaled schema");
        result.Error.Should().BeOfType<DatabaseSchemaFloorException>();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT to_regclass('public.schema_versions'), to_regclass('honua.metadata_v2_snapshots');";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.IsDBNull(0).Should().BeTrue("the failed run must not recreate the deleted journal");
        reader.IsDBNull(1).Should().BeFalse("the physical guarded schema must remain present for diagnosis");
    }

    // A fixture seed that pre-creates part of the migration-owned schema before the first boot:
    // two of migration 031's seven metadata tables with a row, the raster baseline table
    // without its migration-owned EXTERNAL storage, and migration 063's overview table.
    private const string PreSeededSchemaSql = """
        CREATE SCHEMA IF NOT EXISTS honua;
        CREATE TABLE honua.raster_data (
            id BIGSERIAL PRIMARY KEY,
            layer_id INTEGER NOT NULL CONSTRAINT raster_data_layer_id_fk REFERENCES honua.layers(layer_id) ON DELETE CASCADE,
            name VARCHAR(255) NOT NULL,
            description TEXT,
            raster raster NOT NULL,
            acquisition_date TIMESTAMPTZ,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at TIMESTAMPTZ,
            width INTEGER GENERATED ALWAYS AS (ST_Width(raster)) STORED,
            height INTEGER GENERATED ALWAYS AS (ST_Height(raster)) STORED,
            band_count INTEGER GENERATED ALWAYS AS (ST_NumBands(raster)) STORED,
            pixel_type VARCHAR(10) GENERATED ALWAYS AS (ST_BandPixelType(raster, 1)) STORED,
            srid INTEGER GENERATED ALWAYS AS (ST_SRID(raster)) STORED
        );
        CREATE TABLE honua.raster_overviews (
            id BIGSERIAL PRIMARY KEY,
            raster_data_id BIGINT NOT NULL REFERENCES honua.raster_data(id) ON DELETE CASCADE,
            overview_factor INTEGER NOT NULL,
            raster raster NOT NULL,
            ground_resolution DOUBLE PRECISION NOT NULL,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            CONSTRAINT raster_overviews_unique_factor UNIQUE (raster_data_id, overview_factor),
            CONSTRAINT raster_overviews_factor_positive CHECK (overview_factor >= 2)
        );
        ALTER TABLE honua.raster_overviews ALTER COLUMN raster SET STORAGE EXTERNAL;
        CREATE TABLE honua.metadata_v2_snapshots (
            environment TEXT NOT NULL,
            revision BIGINT NOT NULL,
            schema_version TEXT NOT NULL,
            api_version TEXT NOT NULL,
            document JSONB NOT NULL,
            etag TEXT NOT NULL,
            generated_at TIMESTAMPTZ NOT NULL,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            PRIMARY KEY (environment, revision)
        );
        CREATE TABLE honua.metadata_v2_current (
            environment TEXT NOT NULL PRIMARY KEY,
            revision BIGINT NOT NULL,
            etag TEXT NOT NULL,
            activated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            FOREIGN KEY (environment, revision)
                REFERENCES honua.metadata_v2_snapshots(environment, revision) ON DELETE RESTRICT
        );
        INSERT INTO honua.metadata_v2_snapshots (environment, revision, schema_version, api_version, document, etag, generated_at)
        VALUES ('seed-4900', 1, '2', 'v2', '{}'::jsonb, 'seed-etag', NOW());
        INSERT INTO honua.metadata_v2_current (environment, revision, etag) VALUES ('seed-4900', 1, 'seed-etag');
        """;

    private static readonly string[] SeedCreationScripts =
    [
        "src/Honua.Server/Migrations/001_CreateHonuaSchema.sql",
        "src/Honua.Db/Postgres/Migrations/001_CreateRasterTables.sql",
        "src/Honua.Db/Postgres/Migrations/003_CreateRasterLayerStatistics.sql",
        "src/Honua.Server/Migrations/031_CreateMetadataV2Snapshot.sql",
        "src/Honua.Server/Migrations/034_CreateMetadataV2ReleasePackages.sql",
        "src/Honua.Server/Migrations/059_CreateSensorThings.sql",
        "src/Honua.Server/Migrations/063_CreateRasterOverviews.sql",
        "src/Honua.Server/Migrations/064_CreateRasterFootprints.sql",
    ];

    private async Task<string> CreateUnpooledSeedDatabaseAsync()
    {
        // These table-driven cases each own a database. Keeping idle pools for every case
        // exhausts the shared fixture's connection limit before the existing scenarios run.
        var connectionString = new NpgsqlConnectionStringBuilder(await postgres.CreateFreshDatabaseAsync())
        {
            Pooling = false,
        }.ConnectionString;
        await ExecuteAsync(connectionString, "CREATE EXTENSION postgis; CREATE EXTENSION postgis_raster;");
        return connectionString;
    }

    private static async Task CreateCanonicalSeedAsync(string connectionString, string schema = "honua")
    {
        foreach (var path in SeedCreationScripts)
        {
            var sql = await File.ReadAllTextAsync(RepositoryPaths.Resolve(path.Split('/')));
            if (path.EndsWith("001_CreateHonuaSchema.sql", StringComparison.Ordinal))
            {
                sql = FeatureStoreSchemaScriptProvider.Render(
                    new SqlScript(ServerCoreSchemaMigrations.Manifest.InitialSchemaMigration, sql)).Contents;
            }

            await ExecuteAsync(connectionString, sql.Replace("$HonuaSchema$", $"\"{schema}\"", StringComparison.Ordinal));
        }
    }

    [SkippableTheory]
    [InlineData("honua")]
    [InlineData("seed_contract_custom")]
    [InlineData("SeedContractCustom")]
    public async Task SeedAdoptionContract_MatchesEveryCreationMigrationDefinition(string schema)
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the seeded-schema lane.");
        var connectionString = await CreateUnpooledSeedDatabaseAsync();
        await CreateCanonicalSeedAsync(connectionString, schema);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var actual = await PostgresSeedSchemaContract.ReadAsync(connection, schema, CancellationToken.None);
        var tables = actual.Keys.Where(key => key.Property == "table").Select(key => key.Table).ToHashSet();
        actual.Where(entry => tables.Contains(entry.Key.Table)).ToDictionary()
            .Should().BeEquivalentTo(PostgresSeedSchemaContract.Definitions,
                "the read-only contract must cover every creation-time column, constraint and table property");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Database:Schema"] = schema }).Build();
        await new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration)
            .VerifyFirstMigrationAdoptionAsync(connection);
    }

    [SkippableTheory]
    [InlineData("ALTER TABLE honua.raster_data DROP CONSTRAINT raster_data_layer_id_fk", "raster_data")]
    [InlineData("ALTER TABLE honua.raster_data DROP CONSTRAINT raster_data_layer_id_fk", "raster_data", "seed_contract_custom")]
    [InlineData("ALTER TABLE honua.raster_overviews DROP CONSTRAINT raster_overviews_factor_positive", "raster_overviews")]
    [InlineData("ALTER TABLE honua.raster_overviews DROP CONSTRAINT raster_overviews_unique_factor", "raster_overviews")]
    [InlineData("ALTER TABLE honua.raster_statistics ALTER COLUMN band_number TYPE text", "raster_statistics")]
    [InlineData("ALTER TABLE honua.raster_tiles ALTER COLUMN tile_data DROP NOT NULL", "raster_tiles")]
    [InlineData("ALTER TABLE honua.layers DROP COLUMN description", "layers")]
    [InlineData("ALTER SEQUENCE honua.raster_data_id_seq INCREMENT BY 2", "raster_data")]
    [InlineData("ALTER TABLE honua.raster_data ENABLE ROW LEVEL SECURITY", "raster_data")]
    [InlineData("ALTER TABLE honua.raster_data ALTER COLUMN width DROP EXPRESSION", "raster_data")]
    [InlineData("ALTER TABLE honua.metadata_v2_current ALTER COLUMN activated_at DROP DEFAULT", "metadata_v2_current")]
    [InlineData("ALTER TABLE honua.sta_observation DETACH PARTITION honua.sta_observation_default", "sta_observation_default")]
    [InlineData("DROP INDEX honua.idx_raster_data_name; CREATE INDEX idx_raster_data_name ON honua.raster_data(description)", "raster_data")]
    [InlineData("ALTER TABLE honua.raster_data DROP CONSTRAINT raster_data_layer_id_fk; ALTER TABLE honua.raster_data ADD CONSTRAINT raster_data_layer_id_fk FOREIGN KEY (layer_id) REFERENCES honua.layers(layer_id) ON DELETE CASCADE NOT VALID", "raster_data")]
    public async Task CanonicalRunner_AdoptionRejectsStructuralDriftWithoutMutation(
        string drift, string table, string schema = "honua")
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the seeded-schema lane.");
        var connectionString = await CreateUnpooledSeedDatabaseAsync();
        await CreateCanonicalSeedAsync(connectionString);
        await ExecuteAsync(connectionString, drift);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var definitionsBefore = await PostgresSeedSchemaContract.ReadAsync(connection, "honua", CancellationToken.None);
        var before = await CaptureUnmigratedStateAsync(connectionString);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Database:AdoptSeededSchemaOnFirstMigration"] = "true",
                ["Database:Schema"] = schema,
            }).Build();
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration),
            ServerCoreSchemaMigrations.Manifest, configuration: configuration);

        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeFalse();
        plan.Error.Should().BeOfType<DatabaseSchemaFloorException>().Which.Detail.Should().Contain(table);
        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        result.Successful.Should().BeFalse();
        result.Error.Should().BeOfType<DatabaseSchemaFloorException>().Which.Detail.Should().Contain(table);
        (await CaptureUnmigratedStateAsync(connectionString)).Should().Be(before,
            "preflight and apply must reject malformed seed tables without advancing the journal");
        (await PostgresSeedSchemaContract.ReadAsync(connection, "honua", CancellationToken.None))
            .Should().BeEquivalentTo(definitionsBefore, "rejection must preserve the entire physical definition");
    }

    private static async Task<string> ReadCanonicalInitialSchemaSqlAsync()
        => FeatureStoreSchemaScriptProvider.Render(
            new SqlScript(
                ServerCoreSchemaMigrations.Manifest.InitialSchemaMigration,
                await File.ReadAllTextAsync(
                    RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "001_CreateHonuaSchema.sql")))).Contents;

    [SkippableFact]
    public async Task CanonicalRunner_OnNeverMigratedSeededDatabase_FailsClosedNamingEveryUnjournaledFamily()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the seeded-schema lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        await ExecuteAsync(connectionString, await ReadCanonicalInitialSchemaSqlAsync());
        await ExecuteAsync(connectionString, PreSeededSchemaSql);
        var before = await CaptureUnmigratedStateAsync(connectionString);
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest),
            ServerCoreSchemaMigrations.Manifest);

        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);

        result.Successful.Should().BeFalse("adoption of seed-created schema is opt-in");
        var failure = result.Error.Should().BeOfType<DatabaseSchemaFloorException>().Which;
        failure.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal);
        failure.MigrationScript.Should().Be(ServerCoreSchemaMigrations.Manifest.RasterOverviewsMigration);
        failure.Detail.Should().Contain(ServerCoreSchemaMigrations.Manifest.MetadataV2SnapshotMigration,
            "the failure names every unjournaled family, not only the first one in check order")
            .And.Contain("metadata_v2_snapshots, metadata_v2_current")
            .And.Contain("Database:AdoptSeededSchemaOnFirstMigration=true");
        (await CaptureUnmigratedStateAsync(connectionString)).Should().Be(before,
            "a refused first run must not create the journal or any table");
    }

    [SkippableFact]
    public async Task CanonicalRunner_OnNeverMigratedSeededDatabase_WhenAdoptionIsOptedIn_AdoptsAndVerifiesTheFloor()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the seeded-schema lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        await ExecuteAsync(connectionString, await ReadCanonicalInitialSchemaSqlAsync());
        await ExecuteAsync(connectionString, PreSeededSchemaSql);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:AdoptSeededSchemaOnFirstMigration"] = "true" })
            .Build();
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest, configuration: configuration);

        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeTrue($"preflight accepts complete seed-created tables. Error: {plan.Error?.Message}");
        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);

        result.Successful.Should().BeTrue($"the pending migrations adopt the seeded tables. Error: {result.ErrorMessage}");
        result.AppliedScripts.Should().Contain(
        [
            ServerCoreSchemaMigrations.Manifest.RasterOverviewsMigration,
            ServerCoreSchemaMigrations.Manifest.RasterExternalStorageMigration,
            ServerCoreSchemaMigrations.Manifest.MetadataV2SnapshotMigration,
        ]);
        var verify = () => guard.VerifyAsync(connectionString);
        await verify.Should().NotThrowAsync("the complete floor holds after adoption");
        (await CountTablesAsync(
                connectionString,
                "honua",
                "metadata_v2_snapshots",
                "metadata_v2_current",
                "metadata_v2_resources_idx",
                "metadata_v2_services_idx",
                "metadata_v2_publications_idx",
                "metadata_v2_storage_bindings_idx",
                "metadata_v2_connections_idx"))
            .Should().Be(7, "migration 031 creates the five tables the seed did not");

        await AssertSeededAdoptionStateAsync(connectionString);
    }

    private static async Task AssertSeededAdoptionStateAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT etag FROM honua.metadata_v2_current WHERE environment = 'seed-4900'),
                (SELECT a.attstorage::text FROM pg_catalog.pg_attribute a
                 WHERE a.attrelid = 'honua.raster_tiles'::regclass AND a.attname = 'tile_data'),
                (SELECT count(*) FROM pg_catalog.pg_constraint
                 WHERE conrelid IN ('honua.raster_data'::regclass, 'honua.raster_overviews'::regclass)
                   AND conname IN ('raster_data_layer_id_fk', 'raster_overviews_factor_positive')
                   AND convalidated),
                (SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                 WHERE a.attrelid = 'honua.raster_data'::regclass AND a.attname = 'raster' AND NOT a.attisdropped))
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("seed-etag", "adoption keeps the seeded rows");
        reader.GetString(1).Should().Be("e", "migration 055 applies its storage policy to the adopted table");
        reader.GetInt64(2).Should().Be(2, "both reviewed integrity constraints must survive adoption");
        reader.GetBoolean(3).Should().BeFalse("migration 260 drops the monolithic raster_data.raster column");
    }

    [SkippableFact]
    public async Task CanonicalRunner_WhenAdoptionIsOptedIn_RejectsAnIncompleteSeededTableWithoutMutation()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the seeded-schema lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        await ExecuteAsync(connectionString, """
            CREATE SCHEMA honua;
            CREATE TABLE honua.metadata_v2_snapshots (environment text NOT NULL, revision bigint NOT NULL);
            """);
        var before = await CaptureUnmigratedStateAsync(connectionString);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:AdoptSeededSchemaOnFirstMigration"] = "true" })
            .Build();
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration),
            ServerCoreSchemaMigrations.Manifest,
            configuration: configuration);

        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);

        result.Successful.Should().BeFalse("CREATE TABLE IF NOT EXISTS cannot complete a table that already exists");
        var failure = result.Error.Should().BeOfType<DatabaseSchemaFloorException>().Which;
        failure.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal);
        failure.MigrationScript.Should().Be(ServerCoreSchemaMigrations.Manifest.MetadataV2SnapshotMigration);
        failure.Detail.Should().Contain("adoption candidate(s) are incomplete")
            .And.Contain("column metadata_v2_snapshots.schema_version")
            .And.Contain("column metadata_v2_snapshots.document");
        (await CaptureUnmigratedStateAsync(connectionString)).Should().Be(before,
            "an incomplete candidate is rejected before any migration runs");
    }

    [SkippableFact]
    public async Task CanonicalRunner_AdoptionOptIn_DoesNotApplyOnceAnyMigrationIsJournaled()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the seeded-schema lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:AdoptSeededSchemaOnFirstMigration"] = "true" })
            .Build();
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration),
            ServerCoreSchemaMigrations.Manifest,
            configuration: configuration);
        var baseline = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        baseline.Successful.Should().BeTrue($"the test requires a canonical schema baseline. Error: {baseline.ErrorMessage}");
        await ExecuteAsync(connectionString, $"""
            DELETE FROM public.schema_versions
            WHERE scriptname = '{ServerCoreSchemaMigrations.Manifest.MetadataV2SnapshotMigration}';
            """);

        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);

        result.Successful.Should().BeFalse("on a journaled database a missing journal row is divergence, not a seed");
        var failure = result.Error.Should().BeOfType<DatabaseSchemaFloorException>().Which;
        failure.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal);
        failure.MigrationScript.Should().Be(ServerCoreSchemaMigrations.Manifest.MetadataV2SnapshotMigration);
        failure.Detail.Should().NotContain("AdoptSeededSchemaOnFirstMigration");
    }

    private static async Task<string> CaptureUnmigratedStateAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT jsonb_build_object(
                'journal', to_regclass('public.schema_versions') IS NOT NULL,
                'tables', COALESCE((
                    SELECT jsonb_agg(n.nspname || '.' || c.relname ORDER BY n.nspname, c.relname)
                    FROM pg_catalog.pg_class c
                    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname IN ('public', 'honua') AND c.relkind IN ('r', 'p', 'S')
                ), '[]'::jsonb)
            )::text;
            """;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public void AttachmentBindings_PreserveResourcesAndDefaultNonce_AndBindEveryCustomField()
    {
        var contract = Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!;
        contract.CreateMigration.Should().Be("Honua.Server.Migrations.002_CreateAttachmentsTable.sql");
        contract.ImportMigration.Should().Be("Honua.Server.Migrations.125_AddImportedAttachmentIdentity.sql");
        contract.PreambleResourceName.Should().Be("Honua.Server.MigrationContracts.attachment-schema-preamble.v1.sql.template");
        var assembly = typeof(Program).Assembly;
        foreach (var invalid in new[]
        {
            contract with { CreateMigration = "unbound.create.sql" },
            contract with { ImportMigration = "unbound.import.sql" },
            contract with { PreambleResourceName = "unbound.preamble.sql.template" },
            contract with { PreambleResourceSha256 = new string('0', 64) }
        })
        {
            Action describeInvalid = () => AttachmentSchemaScriptProvider.Describe(assembly, "configured", "configured", invalid);
            describeInvalid.Should().Throw<InvalidOperationException>("composition identities and raw hash must bind real resources");
        }
        var bindings = AttachmentSchemaScriptProvider.Describe(assembly, "configured", "honua", Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        bindings.Should().HaveCount(2);
        bindings.Should().OnlyContain(binding => binding.PreambleResourceName == null && binding.PreambleResourceSha256 == null,
            "legacy/default physical authority must not acquire an unused preamble contract");
        using var contractStream = assembly.GetManifestResourceStream(Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.PreambleResourceName)!;
        using var contractBytes = new MemoryStream();
        contractStream.CopyTo(contractBytes);
        var rawContract = contractBytes.ToArray();
        const string expectedContractDigest = "1695edc30a7aac84af47adb03b3d9a4028cdf811d57af9b91c6778ad0195f102";
        Convert.ToHexString(SHA256.HashData(rawContract)).ToLowerInvariant().Should().Be(expectedContractDigest);
        AttachmentSchemaScriptProvider.ValidatePreambleBytes(rawContract, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!).Should().Be(expectedContractDigest);
        var changedContract = (byte[])rawContract.Clone();
        changedContract[0] ^= 1;
        Action changedContractCheck = () => AttachmentSchemaScriptProvider.ValidatePreambleBytes(changedContract, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        changedContractCheck.Should().Throw<InvalidOperationException>();
        Action emptyContractCheck = () => AttachmentSchemaScriptProvider.ValidatePreambleBytes([], Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        emptyContractCheck.Should().Throw<InvalidOperationException>();
        new EmbeddedScriptProvider(assembly, name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .GetScripts(null!).Select(script => script.Name).Should().NotContain(Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.PreambleResourceName,
                "the versioned contract is not independently discovered or journaled as a migration");
        var projectedBindings = AttachmentSchemaScriptProvider.Describe(assembly, "configured", "configured", Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        var preambleBinding = projectedBindings.Single(binding => binding.ScriptName == Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.CreateMigration);
        preambleBinding.PreambleResourceName.Should().Be(Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.PreambleResourceName);
        preambleBinding.PreambleResourceSha256.Should().Be(expectedContractDigest);
        projectedBindings.Single(binding => binding.ScriptName == Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.ImportMigration)
            .PreambleResourceName.Should().BeNull();
        projectedBindings.Single(binding => binding.ScriptName == Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.ImportMigration)
            .PreambleResourceSha256.Should().BeNull();
        foreach (var binding in bindings)
        {
            using var stream = assembly.GetManifestResourceStream(binding.ScriptName)!;
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            binding.ResourceSha256.Should().Be(Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant());
            binding.AttachmentsTable.Should().Be("\"honua\".attachments");
            binding.ImportCleanupTable.Should().Be("\"honua\".import_attachment_cleanup");
            using var sqlReader = new StreamReader(new MemoryStream(bytes.ToArray()));
            var rawSql = sqlReader.ReadToEnd();
            var projected = projectedBindings.Single(item => item.ScriptName == binding.ScriptName);
            projected.ResourceSha256.Should().Be(binding.ResourceSha256);
            var expectedSql = binding.ScriptName == Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.CreateMigration
                ? System.Text.Encoding.UTF8.GetString(rawContract).Replace("$PhysicalSchema$", "\"configured\"", StringComparison.Ordinal) +
                    rawSql.Replace("honua.attachments", "\"configured\".attachments", StringComparison.Ordinal)
                : rawSql.Replace("$HonuaSchema$.attachments", "\"configured\".attachments", StringComparison.Ordinal)
                    .Replace("$HonuaSchema$.import_attachment_cleanup", "\"configured\".import_attachment_cleanup", StringComparison.Ordinal);
            projected.RenderedSqlSha256.Should().Be(Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expectedSql))).ToLowerInvariant());
            new AttachmentSchemaScriptProvider(new EmbeddedScriptProvider(assembly, _ => true), "configured", assembly, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!)
                .Render(new SqlScript(binding.ScriptName, rawSql)).Contents.Should().Be(expectedSql);
        }

        MigrationScriptClassification[] classifications =
        [
            new()
            {
                ScriptName = "reviewed.sql",
                Classification = MigrationSafetyClassification.ContractAnnotated
            }
        ];
        var historical = MigrationSafetyClassifier.ComputeContractApprovalNonce(["reviewed.sql"]);
        PostgresDatabaseMigrationRunner.ComputeApprovalNonce(classifications, []).Should().Be(historical);
        PostgresDatabaseMigrationRunner.ComputeApprovalNonce(classifications,
            AttachmentSchemaScriptProvider.Describe(assembly, "honua", "honua", Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!)).Should().Be(historical);
        var nonce = PostgresDatabaseMigrationRunner.ComputeApprovalNonce(classifications, bindings);
        nonce.Should().NotBe(historical);
        PostgresDatabaseMigrationRunner.ComputeApprovalNonce(classifications, bindings.Reverse().ToArray()).Should().Be(nonce);
        foreach (var bindingSet in new[] { bindings, projectedBindings })
        {
            var bindingNonce = PostgresDatabaseMigrationRunner.ComputeApprovalNonce(classifications, bindingSet);
            foreach (var original in bindingSet)
            {
                List<DatabaseMigrationScriptBinding> mutations =
                [
                    original with { ScriptName = original.ScriptName + ".changed" },
                    original with { ConfiguredSchema = "other_configured" },
                    original with { PhysicalSchema = "other_physical" },
                    original with { AttachmentsTable = "\"other\".attachments" },
                    original with { ImportCleanupTable = "\"other\".import_attachment_cleanup" },
                    original with { ResourceSha256 = new string('a', 64) },
                    original with { RenderedSqlSha256 = new string('b', 64) },
                    original with { PreambleResourceName = "changed-contract.v1.sql.template" },
                    original with { PreambleResourceSha256 = new string('c', 64) }
                ];
                if (original.PreambleResourceName is not null)
                {
                    mutations.Add(original with { PreambleResourceName = null });
                    mutations.Add(original with { PreambleResourceSha256 = null });
                }

                foreach (var mutation in mutations)
                {
                    var changed = bindingSet.Select(binding => binding == original ? mutation : binding).ToArray();
                    PostgresDatabaseMigrationRunner.ComputeApprovalNonce(classifications, changed).Should().NotBe(bindingNonce,
                        $"every physical/resource/rendering field must be approved: {mutation}");
                }
            }
        }

        var renderer = new AttachmentSchemaScriptProvider(new EmbeddedScriptProvider(assembly, _ => true), "configured", assembly, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        var unrelated = new SqlScript("unrelated.sql", "SELECT 'honua.attachments', '$HonuaSchema$.attachments';");
        renderer.Render(unrelated).Contents.Should().Be(unrelated.Contents,
            "rendering is keyed by exact canonical script name, not arbitrary SQL substrings");
        renderer.Render(unrelated).SqlScriptOptions.Should().BeSameAs(unrelated.SqlScriptOptions);
    }

    [SkippableTheory]
    [InlineData("pre125", true)]
    [InlineData("complete", true)]
    [InlineData("missing-cleanup-post125", false)]
    [InlineData("duplicate", false)]
    [InlineData("split", false)]
    [InlineData("partial", false)]
    [InlineData("non-table", false)]
    [InlineData("wrong-type", false)]
    [InlineData("wrong-key", false)]
    [InlineData("wrong-cleanup-key", false)]
    [InlineData("wrong-import-key", false)]
    public async Task AttachmentBinding_RealPhysicalFamilies_ValidatePhaseTypesAndKeys(string state, bool succeeds)
    {
        Skip.IfNot(postgres.Available, "Real PostgreSQL is required for attachment physical binding.");
        var connectionString = await postgres.CreateFreshDatabaseAsync();
        await ExecuteAsync(connectionString, "CREATE SCHEMA honua; CREATE SCHEMA configured; CREATE TABLE public.schema_versions(scriptname text NOT NULL);");
        await ApplyAttachmentResourceAsync(connectionString, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.CreateMigration, "honua");
        await ExecuteAsync(connectionString, $"INSERT INTO public.schema_versions VALUES ('{Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.CreateMigration}');");
        if (state != "pre125")
        {
            await ApplyAttachmentResourceAsync(connectionString, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.ImportMigration, "honua");
            await ExecuteAsync(connectionString, $"INSERT INTO public.schema_versions VALUES ('{Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.ImportMigration}');");
        }

        switch (state)
        {
            case "missing-cleanup-post125":
                await ExecuteAsync(connectionString, "DROP TABLE honua.import_attachment_cleanup;");
                break;
            case "duplicate":
                await ApplyAttachmentResourceAsync(connectionString, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.CreateMigration, "configured");
                await ApplyAttachmentResourceAsync(connectionString, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.ImportMigration, "configured");
                break;
            case "split":
                await ExecuteAsync(connectionString, "ALTER TABLE honua.import_attachment_cleanup SET SCHEMA configured;");
                break;
            case "partial":
                await ExecuteAsync(connectionString, "ALTER TABLE honua.attachments DROP COLUMN filename;");
                break;
            case "non-table":
                await ExecuteAsync(connectionString, "DROP TABLE honua.attachments; CREATE VIEW honua.attachments AS SELECT 1 AS id;");
                break;
            case "wrong-type":
                await ExecuteAsync(connectionString, "ALTER TABLE honua.attachments ALTER COLUMN filename TYPE integer USING 1;");
                break;
            case "wrong-key":
                await ExecuteAsync(connectionString, "ALTER TABLE honua.attachments DROP CONSTRAINT attachments_pkey;");
                break;
            case "wrong-cleanup-key":
                await ExecuteAsync(connectionString, "ALTER TABLE honua.import_attachment_cleanup DROP CONSTRAINT import_attachment_cleanup_pkey;");
                break;
            case "wrong-import-key":
                await ExecuteAsync(connectionString, "ALTER TABLE honua.attachments DROP CONSTRAINT uq_attachment_import_identity;");
                break;
        }

        var before = await CaptureAttachmentAuthorityStateAsync(connectionString);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var resolve = () => PostgresAttachmentSchema.ResolveAsync(connection, "configured", Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        if (succeeds)
        {
            (await resolve()).Should().Be("honua");
            foreach (var defaultSchema in new string?[] { null, string.Empty, "   " })
            {
                (await PostgresAttachmentSchema.ResolveAsync(connection, defaultSchema, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!)).Should().Be("honua",
                    "the existing store API treats omitted and whitespace schema names as the default");
            }
        }
        else
        {
            await resolve.Should().ThrowAsync<AttachmentSchemaBindingException>();
        }

        (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(before, "resolution must not repair DDL or journal state");
    }

    private static async Task ApplyAttachmentResourceAsync(string connectionString, string resource, string physical)
    {
        var assembly = typeof(Program).Assembly;
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        var renderer = new AttachmentSchemaScriptProvider(new EmbeddedScriptProvider(assembly, _ => true), physical, assembly, Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        var original = new SqlScript(resource, await reader.ReadToEndAsync());
        // Legacy setup executes protected 002 literally, without fixture rewriting.
        var rendered = resource == Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!.CreateMigration && physical == "honua"
            ? original : renderer.Render(original);
        await ExecuteAsync(connectionString, rendered.Contents);
    }

    private static async Task<string> CaptureLegacyAttachmentAsync(string connectionString)
        => await CaptureAttachmentAsync(connectionString, "honua");

    private static async Task<string> CaptureAttachmentAuthorityStateAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT jsonb_build_object(
                'schemas', (SELECT jsonb_agg(jsonb_build_object('name', nspname, 'oid', oid) ORDER BY nspname)
                            FROM pg_catalog.pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema'),
                'objects', COALESCE((SELECT jsonb_agg(jsonb_build_object(
                    'schema', n.nspname, 'name', c.relname, 'oid', c.oid, 'kind', c.relkind,
                    'columns', COALESCE((SELECT jsonb_agg(jsonb_build_object(
                        'name', a.attname, 'type', format_type(a.atttypid, a.atttypmod),
                        'notNull', a.attnotnull, 'default', pg_get_expr(d.adbin, d.adrelid)) ORDER BY a.attnum)
                        FROM pg_catalog.pg_attribute a
                        LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                        WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped), '[]'::jsonb),
                    'constraints', COALESCE((SELECT jsonb_agg(jsonb_build_object(
                        'name', con.conname, 'definition', pg_get_constraintdef(con.oid), 'validated', con.convalidated)
                        ORDER BY con.conname) FROM pg_catalog.pg_constraint con WHERE con.conrelid = c.oid), '[]'::jsonb)
                    ) ORDER BY n.nspname, c.relname)
                    FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'), '[]'::jsonb))::text
            """, connection);
        var catalog = (string)(await command.ExecuteScalarAsync())!;
        command.CommandText = "SELECT to_regclass('public.schema_versions') IS NOT NULL";
        var journal = "null";
        if (await command.ExecuteScalarAsync() is true)
        {
            command.CommandText = "SELECT COALESCE(jsonb_agg(scriptname ORDER BY scriptname), '[]'::jsonb)::text FROM public.schema_versions";
            journal = (string)(await command.ExecuteScalarAsync())!;
        }

        return "{\"catalog\":" + catalog + ",\"journal\":" + journal + "}";
    }

    private static async Task<string> CaptureAttachmentAsync(string connectionString, string schema)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        using var identifiers = new NpgsqlCommandBuilder();
        var table = identifiers.QuoteIdentifier(schema) + ".attachments";
        await using var command = new NpgsqlCommand($"""
            SELECT jsonb_build_object('tableOid', @table::regclass::oid,
                'row', to_jsonb(a))::text FROM {table} a WHERE id = 9101
            """, connection);
        command.Parameters.AddWithValue("table", table);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static readonly byte[] _firstAttachmentImportBytes = [1, 2, 3];
    private static readonly byte[] _replacementAttachmentImportBytes = [4, 5];

    [SkippableTheory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "")]
    [InlineData(true, "   ")]
    [InlineData(false, "honua")]
    [InlineData(true, "honua")]
    public async Task AttachmentRuntime_CanonicalVectorAndRasterBoot_UsesProductionRegistrationAndPreservesOverride(
        bool raster, string? attachmentOverride)
    {
        Skip.IfNot(postgres.Available, "Real PostgreSQL and local file storage are required for attachment registration proof.");
        const string schema = "attachment_registered";
        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGis: true, enablePostGisRaster: raster);
        var storageRoot = Path.Join(Path.GetTempPath(), "honua-attachment-registration-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            ["Database:Schema"] = schema,
            ["Attachments:Schema"] = attachmentOverride,
            ["Security:ConnectionEncryption:MasterKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            ["FileStorage:Provider"] = "Local",
            ["FileStorage:LocalStorage:BasePath"] = storageRoot,
            ["FileStorage:EnableAutomaticCleanup"] = "false"
        }).Build();
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest, configuration: configuration);
        var beforePlanning = await CaptureAttachmentAuthorityStateAsync(connectionString);
        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeTrue(plan.ErrorMessage);
        (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(beforePlanning,
            "planning must not create the configured schema or write journal rows");
        plan.ScriptBindings.Should().OnlyContain(binding => binding.PhysicalSchema == schema);
        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        result.Successful.Should().BeTrue(result.ErrorMessage);
        try
        {
            long createdId;
            long importedId;
            string importedPath;
            var generation = Guid.Parse("63ddbe32-e163-4fcf-9c8d-675d55f01f12");
            await using (var provider = CreateAttachmentRegistrationProvider(configuration))
            await using (var scope = provider.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<PostgresAttachmentStore>();
                scope.ServiceProvider.GetRequiredService<IAttachmentStore>().Should().BeSameAs(store);
                if (attachmentOverride == "honua")
                {
                    var before = await CaptureAttachmentAuthorityStateAsync(connectionString);
                    await store.Awaiting(instance => instance.GetAsync(7, 8, 1)).Should().ThrowAsync<AttachmentSchemaBindingException>();
                    (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(before,
                        "an explicit mismatched override must not be silently replaced or repaired");
                    return;
                }
                var created = await store.CreateAsync(7, 8, new Attachment
                {
                    Id = 0,
                    LayerId = 7,
                    FeatureId = 8,
                    Filename = "registered.txt",
                    ContentType = "text/plain",
                    Size = 1,
                    CreatedAt = DateTime.UtcNow,
                    StoragePath = "metadata-only/registered"
                });
                createdId = created.Id;
                (await store.GetAsync(7, 8, createdId)).Should().NotBeNull();
                (await store.HasLegacyAttachmentsAsync(7, CancellationToken.None)).Should().BeFalse(
                    "the production CreateAsync path marks new attachments with Honua origin, not legacy");
                await using (var legacyConnection = new NpgsqlConnection(connectionString))
                {
                    await legacyConnection.OpenAsync();
                    await using var legacyCommand = new NpgsqlCommand("""
                        SELECT attachment_origin='honua' FROM attachment_registered.attachments
                        WHERE id=@id AND layer_id=7 AND feature_id=8
                        """, legacyConnection);
                    legacyCommand.Parameters.AddWithValue("id", createdId);
                    (await legacyCommand.ExecuteScalarAsync()).Should().Be(true);
                    legacyCommand.CommandText = """
                        INSERT INTO attachment_registered.attachments
                            (feature_id, layer_id, filename, content_type, size, created_at, storage_path, attachment_origin)
                        VALUES (8, 7, 'historical-legacy.txt', 'text/plain', 1, CURRENT_TIMESTAMP, 'legacy-fixture/historical', NULL)
                        """;
                    legacyCommand.Parameters.Clear();
                    (await legacyCommand.ExecuteNonQueryAsync()).Should().Be(1);
                }
                (await store.HasLegacyAttachmentsAsync(7, CancellationToken.None)).Should().BeTrue(
                    "a historical unmarked attachment in the same authoritative family must remain detectable");
                await using var first = new MemoryStream(_firstAttachmentImportBytes, writable: false);
                var imported = await store.UploadImportedAsync(9, 10, "fixture-source", 72, 99, Guid.Empty,
                    "import.bin", "application/octet-stream", first, null, CancellationToken.None);
                await using var second = new MemoryStream(_replacementAttachmentImportBytes, writable: false);
                var replacement = await store.UploadImportedAsync(9, 10, "fixture-source", 72, 99, generation,
                    "replacement.bin", "application/octet-stream", second, null, CancellationToken.None);
                replacement.Id.Should().Be(imported.Id, "the canonical import identity upserts the same metadata row");
                replacement.StoragePath.Should().NotBe(imported.StoragePath);
                var files = scope.ServiceProvider.GetRequiredService<ICloudFileStorage>();
                (await files.ExistsAsync(imported.StoragePath)).Should().BeFalse("the actual import cleanup retires the replaced object");
                (await files.DownloadBytesAsync(replacement.StoragePath)).Should().Equal(_replacementAttachmentImportBytes);
                (await store.HasLegacyAttachmentsAsync(9, CancellationToken.None)).Should().BeFalse();
                importedId = replacement.Id;
                importedPath = replacement.StoragePath;
            }
            var restarted = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
            restarted.Successful.Should().BeTrue(restarted.ErrorMessage);
            restarted.AppliedScripts.Should().BeEmpty();
            await using (var provider = CreateAttachmentRegistrationProvider(configuration))
            await using (var scope = provider.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<PostgresAttachmentStore>();
                (await store.GetAsync(7, 8, createdId)).Should().NotBeNull();
                var imported = await store.GetAsync(9, 10, importedId);
                imported.Should().NotBeNull();
                var persisted = imported ?? throw new InvalidOperationException("The imported attachment must survive restart.");
                persisted.StoragePath.Should().Be(importedPath);
                (await scope.ServiceProvider.GetRequiredService<ICloudFileStorage>().DownloadBytesAsync(importedPath))
                    .Should().Equal(_replacementAttachmentImportBytes);
            }
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT count(*)=1 AND bool_and(import_parent_id=72 AND import_attachment_id=99 AND import_generation=@generation)
                FROM attachment_registered.attachments WHERE layer_id=9 AND import_source='fixture-source'
                """, connection);
            command.Parameters.AddWithValue("generation", generation);
            (await command.ExecuteScalarAsync()).Should().Be(true);
            command.CommandText = """
                SELECT attachment_origin='honua' FROM attachment_registered.attachments
                WHERE id=@id AND layer_id=7 AND feature_id=8
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("id", createdId);
            (await command.ExecuteScalarAsync()).Should().Be(true,
                "the real CreateAsync row must retain its Honua origin across restart");
        }
        finally
        {
            if (Directory.Exists(storageRoot)) Directory.Delete(storageRoot, recursive: true);
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachmentRuntime_ExplicitOverride_RequiresTheSameCanonicalAuthority(bool legacyCompatible)
    {
        Skip.IfNot(postgres.Available, "Real PostgreSQL is required for attachment authority comparison.");
        const string metadata = "attachment_authority_meta";
        var physical = legacyCompatible ? "honua" : metadata;
        var overridden = legacyCompatible ? "honua" : "attachment_authority_other";
        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGis: true, enablePostGisRaster: false);
        await ExecuteAsync(connectionString, "CREATE SCHEMA attachment_authority_meta; CREATE SCHEMA honua;");
        // The negative deliberately has no legacy family: both independently valid
        // configured families must not let DI silently choose a different store.
        if (!legacyCompatible)
        {
            await ExecuteAsync(connectionString, "DROP SCHEMA honua;");
        }
        var contract = ServerCoreSchemaMigrations.Manifest.Attachments!;
        await ApplyAttachmentResourceAsync(connectionString, contract.CreateMigration, physical);
        await ApplyAttachmentResourceAsync(connectionString, contract.ImportMigration, physical);
        await ExecuteAsync(connectionString, $"""
            INSERT INTO {physical}.attachments
                (id, feature_id, layer_id, filename, content_type, size, storage_path, attachment_origin)
            VALUES (9101, 72, 73, 'canonical.txt', 'text/plain', 1, 'canonical/row', 'honua');
            """);
        if (!legacyCompatible)
        {
            await ApplyAttachmentResourceAsync(connectionString, contract.CreateMigration, overridden);
            await ApplyAttachmentResourceAsync(connectionString, contract.ImportMigration, overridden);
            await ExecuteAsync(connectionString, $"""
                INSERT INTO {overridden}.attachments
                    (id, feature_id, layer_id, filename, content_type, size, storage_path, attachment_origin)
                VALUES (9101, 72, 73, 'other.txt', 'text/plain', 1, 'other/row', 'honua');
                """);
        }
        var before = await CaptureAttachmentAuthorityStateAsync(connectionString);
        var canonicalRows = await CaptureAttachmentRowsAsync(connectionString, physical);
        var overrideRows = await CaptureAttachmentRowsAsync(connectionString, overridden);
        var original = await CaptureAttachmentAsync(connectionString, physical);
        var storageRoot = Path.Join(Path.GetTempPath(), "honua-attachment-authority-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            ["Database:Schema"] = metadata,
            ["Attachments:Schema"] = overridden,
            ["Security:ConnectionEncryption:MasterKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            ["FileStorage:Provider"] = "Local",
            ["FileStorage:LocalStorage:BasePath"] = storageRoot,
            ["FileStorage:EnableAutomaticCleanup"] = "false"
        }).Build();
        try
        {
            long createdId = 0;
            await using (var provider = CreateAttachmentRegistrationProvider(configuration))
            await using (var scope = provider.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<PostgresAttachmentStore>();
                scope.ServiceProvider.GetRequiredService<IAttachmentStore>().Should().BeSameAs(store);
                if (!legacyCompatible)
                {
                    await store.Awaiting(instance => instance.GetAsync(73, 72, 9101))
                        .Should().ThrowAsync<AttachmentSchemaBindingException>();
                    await store.Awaiting(instance => instance.CreateAsync(73, 72, new Attachment
                    {
                        Id = 0,
                        LayerId = 73,
                        FeatureId = 72,
                        Filename = "denied.txt",
                        ContentType = "text/plain",
                        Size = 1,
                        CreatedAt = DateTime.UtcNow,
                        StoragePath = "metadata-only/denied"
                    })).Should().ThrowAsync<AttachmentSchemaBindingException>();
                    (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(before);
                    (await CaptureAttachmentRowsAsync(connectionString, physical)).Should().Be(canonicalRows);
                    (await CaptureAttachmentRowsAsync(connectionString, overridden)).Should().Be(overrideRows);
                    return;
                }
                var canonical = await store.GetAsync(73, 72, 9101);
                canonical.HasValue.Should().BeTrue();
                canonical.GetValueOrDefault().Filename.Should().Be("canonical.txt");
                var created = await store.CreateAsync(73, 72, new Attachment
                {
                    Id = 0,
                    LayerId = 73,
                    FeatureId = 72,
                    Filename = "same-family.txt",
                    ContentType = "text/plain",
                    Size = 1,
                    CreatedAt = DateTime.UtcNow,
                    StoragePath = "metadata-only/same-family"
                });
                createdId = created.Id;
                (await CaptureAttachmentAsync(connectionString, physical)).Should().Be(original,
                    "the explicit legacy alias must preserve the original row and table OID");
                (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(before,
                    "runtime binding must not create a configured twin or mutate the journal");
            }
            await using (var provider = CreateAttachmentRegistrationProvider(configuration))
            await using (var scope = provider.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<PostgresAttachmentStore>();
                var reloaded = await store.GetAsync(73, 72, createdId);
                reloaded.HasValue.Should().BeTrue();
                reloaded.GetValueOrDefault().Filename.Should().Be("same-family.txt");
                (await CaptureAttachmentAsync(connectionString, physical)).Should().Be(original);
            }
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    private static async Task<string> CaptureAttachmentRowsAsync(string connectionString, string schema)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        using var identifiers = new NpgsqlCommandBuilder();
        var table = identifiers.QuoteIdentifier(schema) + ".attachments";
        await using var command = new NpgsqlCommand($"""
            SELECT COALESCE(jsonb_agg(to_jsonb(a) ORDER BY id), '[]'::jsonb)::text FROM {table} a
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static ServiceProvider CreateAttachmentRegistrationProvider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        Honua.Db.Postgres.ServiceCollectionExtensions.AddPostgreSqlServices(services, configuration, ServerCoreSchemaMigrations.Manifest);
        services.AddCloudFileStorage(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [SkippableFact]
    public async Task AttachmentCustomApproval_AuthorityDriftAfterBackup_RefusesStalePlanAndToken()
    {
        Skip.IfNot(postgres.Available, "Real PostgreSQL is required for locked binding drift proof.");
        const string schema = "attachment_drift";
        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var baseline = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest), ServerCoreSchemaMigrations.Manifest);
        var boot = await baseline.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        boot.Successful.Should().BeTrue(boot.Error?.ToString());
        await SeedLegacyAttachmentAndResetProviderJournalAsync(connectionString, schema);
        var original = await CaptureLegacyAttachmentAsync(connectionString);
        static IConfiguration Configuration(string? nonce) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Schema"] = schema,
                [MigrationSafetyOptions.ApproveContractMigrationsKey] = nonce
            }).Build();
        var configuration = Configuration(null);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest, configuration: configuration);
        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeTrue(plan.Error?.ToString());
        plan.ContractApprovalNonce.Should().NotBeNullOrWhiteSpace();
        var recorder = new AttachmentAuthorityDriftRecorder(connectionString, schema);
        var approved = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest,
            Options.Create(new MigrationSafetyOptions { BackupCommand = "exit 0" }),
            Configuration(plan.ContractApprovalNonce), recorder);
        var rejected = await approved.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        rejected.Successful.Should().BeFalse();
        rejected.ErrorMessage.Should().Contain("binding changed");
        recorder.Mutations.Should().Be(1, "the actual successful backup callback changes only this fixture's authority");
        (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(recorder.AfterMutation);
        (await CaptureAttachmentAsync(connectionString, schema)).Should().Be(original, "test-only relocation preserves data and OID");

        var replanned = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        replanned.Successful.Should().BeTrue(replanned.Error?.ToString());
        replanned.ContractApprovalNonce.Should().NotBe(plan.ContractApprovalNonce);
        replanned.ScriptBindings.Should().OnlyContain(binding => binding.PhysicalSchema == schema);
        var stale = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest,
            configuration: Configuration(plan.ContractApprovalNonce));
        var staleResult = await stale.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        staleResult.Successful.Should().BeFalse();
        staleResult.ErrorMessage.Should().Contain(MigrationSafetyOptions.ApproveContractMigrationsKey);
        (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(recorder.AfterMutation);
        var fresh = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest,
            Options.Create(new MigrationSafetyOptions { BackupCommand = "exit 0" }),
            Configuration(replanned.ContractApprovalNonce));
        var applied = await fresh.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        applied.Successful.Should().BeTrue(applied.Error?.ToString());
        (await CaptureAttachmentAsync(connectionString, schema)).Should().Be(original);
        var restart = await fresh.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        restart.Successful.Should().BeTrue(restart.Error?.ToString());
        restart.AppliedScripts.Should().BeEmpty();
    }

    private static Task SeedLegacyAttachmentAndResetProviderJournalAsync(string connectionString, string schema)
        => ExecuteAsync(connectionString, $"""
            INSERT INTO honua.attachments(id, feature_id, layer_id, filename, content_type, size, storage_path)
            VALUES (9101, 72, 73, 'legacy.txt', 'text/plain', 6, 'preserved/legacy.txt');
            CREATE SCHEMA {schema};
            {DropLegacyRasterTablesSql}
            DELETE FROM public.schema_versions WHERE scriptname LIKE 'Honua.Postgres.Migrations.%'
                OR scriptname = '{ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration}';
            """);

    private sealed class AttachmentAuthorityDriftRecorder(string connectionString, string schema) : IDatabaseMigrationBackupHookRecorder
    {
        public int Mutations { get; private set; }
        public string? AfterMutation { get; private set; }

        public async Task RecordAsync(DatabaseMigrationBackupHookResult result, CancellationToken cancellationToken = default)
        {
            result.Succeeded.Should().BeTrue();
            // This DDL is an adversarial fixture actor, never production migration rendering.
            using var identifiers = new NpgsqlCommandBuilder();
            var quoted = identifiers.QuoteIdentifier(schema);
            await ExecuteAsync(connectionString, $"ALTER TABLE honua.attachments SET SCHEMA {quoted}; ALTER TABLE honua.import_attachment_cleanup SET SCHEMA {quoted};");
            Mutations++;
            AfterMutation = await CaptureAttachmentAuthorityStateAsync(connectionString);
        }
    }

    [SkippableFact]
    public async Task CanonicalRunner_WhenMetadataSchemaIsConfigured_AppliesAndVerifiesGuardedFloorThere()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the configured-schema lane.");

        const string schema = "honua_guard_custom";
        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Schema"] = schema })
            .Build();
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration);
        var runner = new PostgresDatabaseMigrationRunner(
            guard,
            ServerCoreSchemaMigrations.Manifest,
            configuration: configuration);

        var freshPlan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        freshPlan.Successful.Should().BeTrue(freshPlan.Error?.ToString());
        freshPlan.JournalIsNonEmpty.Should().BeFalse();
        freshPlan.ScriptBindings.Should().HaveCount(2).And.OnlyContain(binding => binding.PhysicalSchema == schema);
        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);

        result.Successful.Should().BeTrue(
            $"the canonical migration roots and guard must use the configured schema. Error: {result.ErrorMessage}");
        var verify = () => guard.VerifyAsync(connectionString);
        await verify.Should().NotThrowAsync();
        var attachments = new PostgresAttachmentStore(new TestConnectionProvider(connectionString), null,
            NullLogger<PostgresAttachmentStore>.Instance, schema,
            migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        var created = await attachments.CreateAsync(7, 8, new Attachment
        {
            Id = 0,
            LayerId = 7,
            FeatureId = 8,
            Filename = "configured.txt",
            ContentType = "text/plain",
            Size = 1,
            CreatedAt = DateTime.UtcNow,
            StoragePath = "configured/file"
        });
        (await attachments.GetAsync(7, 8, created.Id)).Should().NotBeNull();
        var restart = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        restart.Successful.Should().BeTrue(restart.Error?.ToString());
        restart.AppliedScripts.Should().BeEmpty();

        await ExecuteAsync(connectionString, $"""
            INSERT INTO {schema}.sta_thing(id, name, description) VALUES ({ConfiguredThingId}, 'Configured station', 'Configured schema');
            """);
        var observationStore = new PostgresObservationStore(
            new TestConnectionProvider(connectionString),
            guard,
            ServerCoreSchemaMigrations.Manifest,
            schema);
        var things = await observationStore.QueryEntitiesAsync("Things", new SensorThingsEntityQuery(null, [], "d.id ASC", 0, 10), CancellationToken.None);
        things.Entities.Should().ContainSingle(thing => thing.GetProperty("@iot.id").GetInt64() == ConfiguredThingId,
            "runtime SensorThings SQL must read from the same configured schema the guard verified");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)::int
            FROM information_schema.tables
            WHERE table_schema = @schema
              AND table_name IN (
                  'raster_data',
                  'raster_tiles',
                  'raster_layer_statistics',
                  'metadata_v2_snapshots',
                  'metadata_v2_release_packages',
                  'sta_thing')
            """;
        command.Parameters.AddWithValue("schema", schema);
        (await command.ExecuteScalarAsync()).Should().Be(6);

        (await CountTablesAsync(
                connectionString,
                "honua",
                "feature_change_outbox",
                "feature_changes",
                "alert_events"))
            .Should().Be(3, "migration 110 owns governed lineage in the canonical honua schema");
    }

    [SkippableFact]
    public async Task CanonicalRunner_WithoutOptionalRasterExtension_DoesNotInstallOrJournalRasterRoot()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the optional-raster lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGis: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);

        var result = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);

        result.Successful.Should().BeTrue(
            $"a vector-only PostgreSQL deployment must not require postgis_raster. Error: {result.ErrorMessage}");
        result.AppliedScripts.Should().NotContain(PostgresCoreSchemaGuard.RasterTablesMigration);
        await guard.Awaiting(instance => instance.VerifyAsync(connectionString)).Should().NotThrowAsync();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_extension WHERE extname = 'postgis_raster'),
                   EXISTS (
                    SELECT 1 FROM public.schema_versions
                    WHERE scriptname LIKE 'Honua.Postgres.Migrations.%'),
                   to_regclass('honua.raster_data') IS NOT NULL;
            """;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetBoolean(0).Should().BeFalse(
                "the application migration root must preserve postgis_raster as an infrastructure choice");
            reader.GetBoolean(1).Should().BeFalse("the skipped provider root must not be journaled");
            reader.GetBoolean(2).Should().BeFalse("the skipped provider root must not create raster tables");
        }

        var rasterRequirement = async () =>
            await guard.VerifyRequirementAsync(connection, DatabaseSchemaRequirement.RasterExternalStorage);
        await rasterRequirement.Should().ThrowAsync<DatabaseSchemaFloorException>(
            "full startup readiness may omit raster, but a raster operation must still fail closed");
    }

    [SkippableFact]
    public async Task CanonicalRunner_WhenRasterIsEnabledAfterVectorOnlyBoot_CompletesJournaledNoOpTables()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the late-raster lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGis: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);

        var vectorBaseline = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        vectorBaseline.Successful.Should().BeTrue(
            $"the vector-only baseline must migrate cleanly. Error: {vectorBaseline.ErrorMessage}");
        vectorBaseline.AppliedScripts.Should().Contain(ServerCoreSchemaMigrations.Manifest.RasterOverviewsMigration);
        vectorBaseline.AppliedScripts.Should().Contain(ServerCoreSchemaMigrations.Manifest.RasterFootprintsMigration);
        vectorBaseline.AppliedScripts.Should().NotContain(PostgresCoreSchemaGuard.RasterLateProvisioningMigration);
        (await CountTablesAsync(connectionString, "honua", "raster_overviews", "raster_footprints"))
            .Should().Be(0, "server migrations 063/064 are intentional no-ops without postgis_raster");

        await ExecuteAsync(connectionString, "CREATE EXTENSION postgis_raster;");

        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeTrue(
            $"the provider root must be plannable over journaled server no-ops. Error: {plan.ErrorMessage}");
        plan.PendingScripts.Should().Contain(PostgresCoreSchemaGuard.RasterLateProvisioningMigration);
        plan.ContractScriptNames.Should().Equal(
            PostgresCoreSchemaGuard.RasterTablesMigration,
            "Honua.Postgres.Migrations.260_DropRasterDataPayload.sql");
        AssertLegacyAttachmentPlanBindings(plan, "honua");
        var beforeApproval = await CaptureAttachmentAuthorityStateAsync(connectionString);
        var refused = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        refused.Successful.Should().BeFalse("late raster discovery includes the reviewed provider contract script");
        (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(beforeApproval);
        var approvedConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [MigrationSafetyOptions.ApproveContractMigrationsKey] = plan.ContractApprovalNonce
        }).Build();
        runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest,
            configuration: approvedConfiguration);

        var rasterUpgrade = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        rasterUpgrade.Successful.Should().BeTrue(
            $"late raster enablement must provision every guarded table. Error: {rasterUpgrade.ErrorMessage}");
        rasterUpgrade.AppliedScripts.Should().Contain(PostgresCoreSchemaGuard.RasterLateProvisioningMigration);
        (await CountTablesAsync(connectionString, "honua", "raster_overviews", "raster_footprints"))
            .Should().Be(2);
        await guard.Awaiting(instance => instance.VerifyAsync(connectionString)).Should().NotThrowAsync();

        await ExecuteAsync(connectionString, $"""
            DELETE FROM public.schema_versions
            WHERE scriptname = '{PostgresCoreSchemaGuard.RasterLateProvisioningMigration}';
            """);
        var beforeDivergenceCheck = await CaptureAttachmentAuthorityStateAsync(connectionString);
        var verifyDivergence = () => guard.VerifyAsync(connectionString);
        var exception = await verifyDivergence.Should().ThrowAsync<DatabaseSchemaFloorException>();
        exception.Which.MigrationScript.Should().Be(PostgresCoreSchemaGuard.RasterLateProvisioningMigration);
        exception.Which.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal);
        (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(beforeDivergenceCheck,
            "late-raster verification must never recreate a journal receipt");
    }

    [SkippableFact]
    public async Task CanonicalRunner_OnLegacyConfiguredSchema_AdoptsJournaledGuardedFamiliesForward()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the configured-schema upgrade lane.");

        const string schema = "honua_guard_adopted";
        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var baselineGuard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var baselineRunner = new PostgresDatabaseMigrationRunner(
            baselineGuard,
            ServerCoreSchemaMigrations.Manifest);
        var baseline = await baselineRunner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        baseline.Successful.Should().BeTrue(
            $"the test requires a canonical legacy baseline. Error: {baseline.ErrorMessage}");

        var legacyPackageId = Guid.Parse("72c1fbc0-e898-4e04-99d5-a16534e8f714");
        await ExecuteAsync(connectionString, """
            INSERT INTO honua.attachments(id, feature_id, layer_id, filename, content_type, size, storage_path)
            VALUES (9101, 72, 73, 'legacy.txt', 'text/plain', 6, 'preserved/legacy.txt');
            """);
        var legacyAttachment = await CaptureLegacyAttachmentAsync(connectionString);
        await ExecuteAsync(connectionString, $"""
            INSERT INTO honua.sta_thing(id, name, description) VALUES ({LegacyThingId}, 'Legacy station', 'Written before adoption');
            """);
        await ExecuteAsync(connectionString, $"""
            INSERT INTO honua.metadata_v2_release_packages (
                package_id,
                package_key,
                package_namespace,
                status,
                source_environment,
                source_revision,
                source_etag,
                target_environments,
                entries,
                package_metadata,
                created_by)
            VALUES (
                '{legacyPackageId}'::uuid,
                'legacy-package',
                'ops',
                'ready',
                'legacy',
                42,
                'etag-42',
                jsonb_build_array('production'),
                '[]'::jsonb,
                jsonb_build_object('id', '{legacyPackageId}', 'name', 'legacy-package', 'namespace', 'ops'),
                'upgrade-regression');
            """);

        // Reproduce a legacy deployment: server migrations 031/059 are journaled in
        // public while their guarded tables are in honua, and the provider migration
        // root plus the forward adoption migration are not part of that journal.
        await ExecuteAsync(connectionString, $"""
            {DropLegacyRasterTablesSql}
            DELETE FROM public.schema_versions
            WHERE scriptname LIKE 'Honua.Postgres.Migrations.%'
               OR scriptname = '{ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration}';
            """);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Schema"] = schema })
            .Build();
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration);
        var runner = new PostgresDatabaseMigrationRunner(
            guard,
            ServerCoreSchemaMigrations.Manifest,
            configuration: configuration);

        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeTrue(
            $"the one forward adoption migration must be reachable before the configured-schema floor is enforced. Error: {plan.ErrorMessage}");
        plan.PendingScripts.Should().Contain(ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration);
        plan.HasContractScripts.Should().BeTrue("moving guarded tables is a contract-phase operation");
        // The default-schema baseline never discovers 227, 231, or 242, so the configured upgrade also
        // plans the registry, feature store, and metadata snapshot adoptions out of honua.
        plan.ContractScriptNames.Should().Equal(
            PostgresCoreSchemaGuard.RasterTablesMigration,
            ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration,
            ServerCoreSchemaMigrations.Manifest.ConfiguredRegistryAdoptionMigration,
            ServerCoreSchemaMigrations.Manifest.ConfiguredFeatureStoreAdoptionMigration,
            ServerCoreSchemaMigrations.Manifest.ConfiguredFeatureStoreMetadataAdoptionMigration,
            RasterBlockSql.DropPayloadMigrationResourceName);
        AssertLegacyAttachmentPlanBindings(plan, schema);

        var beforeBlockedRun = await CaptureAttachmentAuthorityStateAsync(connectionString);
        var blockedResult = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        blockedResult.Successful.Should().BeFalse(
            "schema adoption must not run while older nodes may still target the legacy schema");
        blockedResult.ErrorMessage.Should().Contain(MigrationSafetyOptions.ApproveContractMigrationsKey);
        (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(beforeBlockedRun,
            "the upgrade gate must block before moving tables or advancing either migration root");

        var approvalNonce = plan.ContractApprovalNonce;
        approvalNonce.Should().NotBeNullOrWhiteSpace();
        var approvedConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Schema"] = schema,
                [MigrationSafetyOptions.ApproveContractMigrationsKey] = approvalNonce,
            })
            .Build();
        var approvedGuard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, approvedConfiguration);
        var approvedRunner = new PostgresDatabaseMigrationRunner(
            approvedGuard,
            ServerCoreSchemaMigrations.Manifest,
            configuration: approvedConfiguration);

        var result = await approvedRunner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);

        result.Successful.Should().BeTrue(
            $"the journaled forward migration must adopt complete legacy families. Error: {result.ErrorMessage}");
        result.AppliedScripts.Should().Contain(ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration);
        result.AppliedScripts.Should().Contain(ServerCoreSchemaMigrations.Manifest.ConfiguredRegistryAdoptionMigration);
        await approvedGuard.Awaiting(instance => instance.VerifyAsync(connectionString)).Should().NotThrowAsync();
        (await CaptureLegacyAttachmentAsync(connectionString)).Should().Be(legacyAttachment,
            "the configured upgrade must preserve the physical attachment OID and all legacy row bytes");
        var attachmentStore = new PostgresAttachmentStore(new TestConnectionProvider(connectionString), null,
            NullLogger<PostgresAttachmentStore>.Instance, schema,
            migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!);
        var found = await attachmentStore.GetAsync(73, 72, 9101);
        found.Should().NotBeNull();
        var preserved = found ?? throw new InvalidOperationException("The migrated legacy attachment must exist.");
        preserved.StoragePath.Should().Be("preserved/legacy.txt");
        (await attachmentStore.HasLegacyAttachmentsAsync(73, CancellationToken.None)).Should().BeTrue();
        var createdAttachment = await attachmentStore.CreateAsync(73, 72, preserved with
        {
            Id = 0,
            Filename = "new.txt",
            StoragePath = "new/new.txt"
        });
        (await attachmentStore.GetAsync(73, 72, createdAttachment.Id)).Should().NotBeNull();
        var restarted = await approvedRunner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        restarted.Successful.Should().BeTrue(restarted.ErrorMessage);
        restarted.AppliedScripts.Should().BeEmpty();
        (await CaptureLegacyAttachmentAsync(connectionString)).Should().Be(legacyAttachment);

        var observationStore = new PostgresObservationStore(
            new TestConnectionProvider(connectionString),
            approvedGuard,
            ServerCoreSchemaMigrations.Manifest,
            schema);
        (await observationStore.QueryEntitiesAsync("Things", new SensorThingsEntityQuery(null, [], "d.id ASC", 0, 10), CancellationToken.None))
            .Entities.Should().ContainSingle(thing => thing.GetProperty("@iot.id").GetInt64() == LegacyThingId,
                "the adopted SensorThings rows must remain available through configured-schema runtime SQL");

        var releasePackageStore = new PostgresMetadataReleasePackageStore(
            new TestConnectionProvider(connectionString),
            approvedGuard,
            schema);
        var adoptedPackage = await releasePackageStore.GetAsync(legacyPackageId);
        adoptedPackage.Should().NotBeNull();
        adoptedPackage!.Metadata.Name.Should().Be("legacy-package",
            "migration 034 package rows must move with their journaled table");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (
                    SELECT COUNT(*)
                    FROM information_schema.tables
                    WHERE table_schema = @schema
                      AND table_name IN (
                          'raster_data',
                          'raster_tiles',
                          'raster_layer_statistics',
                          'metadata_v2_snapshots',
                          'metadata_v2_release_packages',
                          'sta_thing'))::int,
                   (
                    SELECT COUNT(*)
                    FROM information_schema.tables
                    WHERE table_schema = 'honua'
                      AND table_name IN (
                          'raster_data',
                          'raster_tiles',
                          'raster_layer_statistics',
                          'metadata_v2_snapshots',
                          'metadata_v2_release_packages',
                          'sta_thing'))::int,
                   EXISTS (
                    SELECT 1 FROM public.schema_versions WHERE scriptname = @adoption);
            """;
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("adoption", ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(6);
        reader.GetInt32(1).Should().Be(0);
        reader.GetBoolean(2).Should().BeTrue();
    }

    [SkippableTheory]
    [InlineData("journal")]
    [InlineData("renderer_version")]
    [InlineData("renderer_payload_sha256")]
    [InlineData("version_type")]
    [InlineData("version_nullable")]
    [InlineData("version_default_missing")]
    [InlineData("version_default_nonzero")]
    [InlineData("hash_type")]
    [InlineData("hash_notnull")]
    [InlineData("hash_default")]
    public async Task Guard_WhenRasterProvenanceFloorDiverges_FailsAtStartupWithoutMutation(string scenario)
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the schema-divergence lane.");
        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);
        var migrated = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        migrated.Successful.Should().BeTrue(migrated.ErrorMessage);
        await guard.Awaiting(g => g.VerifyAsync(connectionString)).Should().NotThrowAsync();
        var alteration = scenario switch
        {
            "journal" => $"DELETE FROM public.schema_versions WHERE scriptname = '{PostgresCoreSchemaGuard.RasterTileProvenanceMigration}'; " +
                         "ALTER TABLE honua.raster_tiles DROP COLUMN renderer_version, DROP COLUMN renderer_payload_sha256;",
            "renderer_version" => "ALTER TABLE honua.raster_tiles DROP COLUMN renderer_version;",
            "renderer_payload_sha256" => "ALTER TABLE honua.raster_tiles DROP COLUMN renderer_payload_sha256;",
            "version_type" => "ALTER TABLE honua.raster_tiles ALTER COLUMN renderer_version TYPE bigint;",
            "version_nullable" => "ALTER TABLE honua.raster_tiles ALTER COLUMN renderer_version DROP NOT NULL;",
            "version_default_missing" => "ALTER TABLE honua.raster_tiles ALTER COLUMN renderer_version DROP DEFAULT;",
            "version_default_nonzero" => "ALTER TABLE honua.raster_tiles ALTER COLUMN renderer_version SET DEFAULT 1;",
            "hash_type" => "ALTER TABLE honua.raster_tiles ALTER COLUMN renderer_payload_sha256 TYPE text USING renderer_payload_sha256::text;",
            "hash_notnull" => "ALTER TABLE honua.raster_tiles ALTER COLUMN renderer_payload_sha256 SET NOT NULL;",
            "hash_default" => "ALTER TABLE honua.raster_tiles ALTER COLUMN renderer_payload_sha256 SET DEFAULT '\\x'::bytea;",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        await ExecuteAsync(connectionString, alteration);
        var before = await CaptureStateAsync(connectionString);
        var act = () => guard.VerifyAsync(connectionString);
        var exception = await act.Should().ThrowAsync<DatabaseSchemaFloorException>();
        exception.Which.MigrationScript.Should().Be(PostgresCoreSchemaGuard.RasterTileProvenanceMigration);
        exception.Which.FailureKind.Should().Be(scenario == "journal"
            ? DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
            : DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema);
        (await CaptureStateAsync(connectionString)).Should().Be(before,
            "skip-migrations startup verification must never repair the schema or advance the journal");
    }

    [SkippableFact]
    public async Task Guard_WhenRasterBaselineMatchesAndJournalOmitsIt_RecordsAdoptionWithoutReapplyingOrDropping()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the raster-baseline adoption lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);
        var migrated = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        migrated.Successful.Should().BeTrue(migrated.ErrorMessage);

        var beforeOids = await ReadRasterBaselineOidsAsync(connectionString);
        beforeOids.Should().HaveCount(3);
        await ExecuteAsync(connectionString, $"""
            DELETE FROM public.schema_versions
            WHERE scriptname = '{PostgresCoreSchemaGuard.RasterTablesMigration}';
            DELETE FROM public.schema_version_reader_compatibility
            WHERE script_name = '{PostgresCoreSchemaGuard.RasterTablesMigration}';
            """);

        var adopted = await guard.TryAdoptMatchingRasterBaselineAsync(connectionString);
        adopted.Should().Be(PostgresCoreSchemaGuard.RasterTablesMigration);
        (await ReadRasterBaselineOidsAsync(connectionString)).Should().Equal(beforeOids,
            "adoption records the journal receipt and must not drop or recreate the baseline tables");
        (await CountScriptsAsync(connectionString, PostgresCoreSchemaGuard.RasterTablesMigration))
            .Should().Be(1);
        (await CountReaderDeclarationsAsync(connectionString, PostgresCoreSchemaGuard.RasterTablesMigration))
            .Should().Be(0, "adoption must not pretend the migration ran and declare reader compatibility");

        var again = await guard.TryAdoptMatchingRasterBaselineAsync(connectionString);
        again.Should().BeNull("a second pass sees the adoption receipt and does not insert another");
        (await CountScriptsAsync(connectionString, PostgresCoreSchemaGuard.RasterTablesMigration))
            .Should().Be(1);

        await guard.Awaiting(instance => instance.VerifyAsync(connectionString)).Should().NotThrowAsync();
        var rerun = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        rerun.Successful.Should().BeTrue(rerun.ErrorMessage);
        rerun.AppliedScripts.Should().NotContain(PostgresCoreSchemaGuard.RasterTablesMigration,
            "the adopted receipt is not a new DbUp apply");
    }

    [SkippableFact]
    public async Task Guard_WhenRasterUpdatedAtTriggerIsMissing_DoesNotAdoptTheBaseline()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the raster-baseline adoption lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);
        var migrated = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        migrated.Successful.Should().BeTrue(migrated.ErrorMessage);
        await ExecuteAsync(connectionString, $"""
            DELETE FROM public.schema_versions
            WHERE scriptname = '{PostgresCoreSchemaGuard.RasterTablesMigration}';
            DELETE FROM public.schema_version_reader_compatibility
            WHERE script_name = '{PostgresCoreSchemaGuard.RasterTablesMigration}';
            DROP TRIGGER trg_raster_data_updated_at ON honua.raster_data;
            """);

        var adopted = await guard.TryAdoptMatchingRasterBaselineAsync(connectionString);
        adopted.Should().BeNull("adoption must not journal a baseline whose updated_at trigger is missing");
        (await CountScriptsAsync(connectionString, PostgresCoreSchemaGuard.RasterTablesMigration))
            .Should().Be(0);
    }

    [SkippableTheory]
    [InlineData("missing")]
    [InlineData("partial")]
    public async Task Guard_WhenRasterBaselineIsMissingOrIncomplete_DoesNotAdoptAndKeepsTheFloor(string scenario)
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the raster-baseline adoption lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGis: true);
        var tables = scenario == "missing"
            ? """
              CREATE TABLE honua.raster_layer_statistics (layer_id integer);
              """
            : """
              CREATE TABLE honua.raster_data (id integer);
              CREATE TABLE honua.raster_statistics (id integer);
              CREATE TABLE honua.raster_tiles (id integer);
              """;
        await ExecuteAsync(connectionString, $"""
            CREATE SCHEMA honua;
            {tables}
            CREATE TABLE public.schema_versions (
                schemaversionsid serial PRIMARY KEY,
                scriptname varchar(255) NOT NULL,
                applied timestamp NOT NULL);
            INSERT INTO public.schema_versions (scriptname, applied)
            VALUES ('Honua.Server.Migrations.091_RenormalizeGeocodeReferenceSearchText.sql', NOW());
            """);

        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var before = await CaptureStateAsync(connectionString);
        var adopted = await guard.TryAdoptMatchingRasterBaselineAsync(connectionString);
        adopted.Should().BeNull("only a complete baseline that matches the creation contract is adopted");
        (await CaptureStateAsync(connectionString)).Should().Be(before);

        var exception = await guard.Awaiting(instance => instance.VerifyAsync(connectionString))
            .Should().ThrowAsync<DatabaseSchemaFloorException>();
        exception.Which.MigrationScript.Should().Be(PostgresCoreSchemaGuard.RasterTablesMigration);
        exception.Which.FailureKind.Should().Be(scenario == "missing"
            ? DatabaseSchemaFloorFailureKind.MigrationNotApplied
            : DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal);
        (await CaptureStateAsync(connectionString)).Should().Be(before,
            "a missing or incomplete raster schema stays a read-only floor failure");
    }

    private static async Task<IReadOnlyList<uint>> ReadRasterBaselineOidsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.oid
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'honua'
              AND c.relname IN ('raster_data', 'raster_statistics', 'raster_tiles')
            ORDER BY c.relname;
            """;
        var oids = new List<uint>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            oids.Add(reader.GetFieldValue<uint>(0));
        }

        return oids;
    }

    private static async Task<int> CountScriptsAsync(string connectionString, string scriptName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)::int
            FROM public.schema_versions
            WHERE scriptname = @script;
            """;
        command.Parameters.AddWithValue("script", scriptName);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<int> CountReaderDeclarationsAsync(string connectionString, string scriptName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)::int
            FROM public.schema_version_reader_compatibility
            WHERE script_name = @script;
            """;
        command.Parameters.AddWithValue("script", scriptName);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    [SkippableFact]
    public async Task Guard_WhenRasterBaselineJournalEntryIsMissing_FullVerificationFailsWithoutMutation()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the schema-divergence lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);
        var migrationResult = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        migrationResult.Successful.Should().BeTrue(
            $"the test requires a canonical journal/schema baseline. Error: {migrationResult.ErrorMessage}");

        await ExecuteAsync(connectionString, $"""
            DELETE FROM public.schema_versions
            WHERE scriptname = '{PostgresCoreSchemaGuard.RasterTablesMigration}';
            """);
        var before = await CaptureStateAsync(connectionString);

        var act = () => guard.VerifyAsync(connectionString);
        var exception = await act.Should().ThrowAsync<DatabaseSchemaFloorException>();
        exception.Which.MigrationScript.Should().Be(PostgresCoreSchemaGuard.RasterTablesMigration);
        exception.Which.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal);

        (await CaptureStateAsync(connectionString)).Should().Be(before,
            "startup/DR verification must not repair a provider baseline journal gap");
    }

    [SkippableFact]
    public async Task Guard_WhenJournaledMetadataReleasePackagesTableIsMissing_FullVerificationFailsWithoutMutation()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the schema-divergence lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGis: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);
        var migrationResult = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        migrationResult.Successful.Should().BeTrue(
            $"the test requires a canonical journal/schema baseline. Error: {migrationResult.ErrorMessage}");

        await ExecuteAsync(connectionString, "DROP TABLE honua.metadata_v2_release_packages;");
        var before = await CaptureStateAsync(connectionString);

        var act = () => guard.VerifyAsync(connectionString);
        var exception = await act.Should().ThrowAsync<DatabaseSchemaFloorException>();
        exception.Which.MigrationScript.Should().Be(
            ServerCoreSchemaMigrations.Manifest.MetadataV2ReleasePackagesMigration);
        exception.Which.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema);
        exception.Which.Detail.Should().Contain("metadata_v2_release_packages");

        (await CaptureStateAsync(connectionString)).Should().Be(before,
            "startup/DR verification must not repair a missing release-package table");
    }

    [SkippableFact]
    public async Task CanonicalRunner_OnPartialConfiguredAdoptionTarget_FailsClosedWithoutMutation()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the configured-schema divergence lane.");

        const string schema = "honua_guard_partial";
        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGis: true);
        var baselineRunner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest),
            ServerCoreSchemaMigrations.Manifest);
        var baseline = await baselineRunner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        baseline.Successful.Should().BeTrue();
        await ExecuteAsync(connectionString, $"""
            DELETE FROM public.schema_versions
            WHERE scriptname = '{ServerCoreSchemaMigrations.Manifest.ConfiguredSchemaAdoptionMigration}';
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.sta_thing (id bigint PRIMARY KEY, name text, description text);
            """);
        var before = await CaptureStateAsync(connectionString, schema);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Schema"] = schema })
            .Build();
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration),
            ServerCoreSchemaMigrations.Manifest,
            configuration: configuration);

        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);

        plan.Successful.Should().BeFalse("a partial adoption target is ambiguous and must require operator repair");
        plan.Error.Should().BeOfType<DatabaseSchemaFloorException>();
        (await CaptureStateAsync(connectionString, schema)).Should().Be(before,
            "adoption preflight must neither move tables nor advance the journal when target state is partial");
    }

    [SkippableTheory]
    [InlineData("raster_data")]
    [InlineData("raster_statistics")]
    public async Task Guard_WhenJournaledRasterBaselineTableIsMissing_FullVerificationFailsWithoutMutation(
        string missingTable)
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the schema-divergence lane.");

        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGisRaster: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);
        var migrationResult = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        migrationResult.Successful.Should().BeTrue(
            $"the test requires a canonical journal/schema baseline. Error: {migrationResult.ErrorMessage}");

        await ExecuteAsync(connectionString, $"DROP TABLE honua.{missingTable} CASCADE;");
        var before = await CaptureStateAsync(connectionString);

        var act = () => guard.VerifyAsync(connectionString);
        var exception = await act.Should().ThrowAsync<DatabaseSchemaFloorException>();
        exception.Which.MigrationScript.Should().Be(PostgresCoreSchemaGuard.RasterTablesMigration);
        exception.Which.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema);
        exception.Which.Detail.Should().Contain($"honua.{missingTable}");

        var after = await CaptureStateAsync(connectionString);
        after.Should().Be(before, "full startup/DR verification must be read-only when a restored table is missing");
    }

    [SkippableFact]
    public async Task CanonicalRunner_WhenSeedCreatesRasterTablesAfterVectorOnlyBoot_AdoptsThemOnRestartAndServesStatistics()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the late-raster seed lane.");

        // An operator enables postgis_raster after the first boot: Honua boots and migrates
        // before postgis_raster exists, the operator then enables the extension and runs the
        // raster provider scripts by hand, without journal rows, and Honua restarts.
        var connectionString = await postgres.CreateFreshDatabaseAsync(enablePostGis: true);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);

        var firstBoot = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        firstBoot.Successful.Should().BeTrue(
            $"the vector-only first boot must migrate cleanly. Error: {firstBoot.ErrorMessage}");
        firstBoot.AppliedScripts.Should().NotContain(PostgresCoreSchemaGuard.RasterLayerStatisticsMigration);

        await CreateRasterTablesWithoutJournalAsync(connectionString);
        (await CountTablesAsync(connectionString, "honua", "raster_data", "raster_layer_statistics"))
            .Should().Be(2, "the hand-run scripts create the raster tables without journal rows");

        // A 3x2 8BUI band whose zero cell is nodata. Expected statistics are derived from the
        // literal pixel values below, not from anything the server computes.
        int[][] pixels = [[1, 2, 3], [4, 0, 6]];
        const int noData = 0;
        var probeRasterId = await InsertProbeRasterAsync(connectionString, pixels, noData);
        var valid = pixels.SelectMany(row => row).Where(value => value != noData).ToArray();
        var expectedMean = valid.Average();
        var expectedStdDev = Math.Sqrt(valid.Sum(value => (value - expectedMean) * (value - expectedMean)) / valid.Length);

        var rasterStore = new PostgresRasterStore(
            new TestConnectionProvider(connectionString),
            NullLogger<PostgresRasterStore>.Instance,
            guard,
            schemaName: "honua");

        // Until migrations run again the request path still fails closed, and says what heals it.
        var beforeRestart = () => rasterStore.GetMosaicStatisticsAsync(0, [probeRasterId], RasterMergeStrategy.Newest);
        var floor = await beforeRestart.Should().ThrowAsync<DatabaseSchemaFloorException>();
        floor.Which.MigrationScript.Should().Be(PostgresCoreSchemaGuard.RasterLayerStatisticsMigration);
        floor.Which.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal);
        floor.Which.Detail.Should().Contain("restart the server");

        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeTrue(
            $"a complete seed-created statistics table must be adoptable by the pending provider root. Error: {plan.ErrorMessage}");
        plan.PendingScripts.Should().Contain(new[]
        {
            PostgresCoreSchemaGuard.RasterTablesMigration,
            PostgresCoreSchemaGuard.RasterLayerStatisticsMigration,
            PostgresCoreSchemaGuard.RasterLateProvisioningMigration,
        });
        plan.ContractScriptNames.Should().Equal(
            PostgresCoreSchemaGuard.RasterTablesMigration,
            "Honua.Postgres.Migrations.260_DropRasterDataPayload.sql");
        AssertLegacyAttachmentPlanBindings(plan, "honua");
        var beforeApproval = await CaptureAttachmentAuthorityStateAsync(connectionString);
        var refused = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        refused.Successful.Should().BeFalse("late raster discovery includes the reviewed provider contract script");
        (await CaptureAttachmentAuthorityStateAsync(connectionString)).Should().Be(beforeApproval);
        var approvedConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [MigrationSafetyOptions.ApproveContractMigrationsKey] = plan.ContractApprovalNonce
        }).Build();
        runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest,
            configuration: approvedConfiguration);

        var restart = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        restart.Successful.Should().BeTrue(
            $"the restart after late raster enablement must journal the provider root. Error: {restart.ErrorMessage}");
        restart.AppliedScripts.Should().Contain(PostgresCoreSchemaGuard.RasterLayerStatisticsMigration);
        await guard.Awaiting(instance => instance.VerifyAsync(connectionString)).Should().NotThrowAsync();

        var statistics = await rasterStore.GetMosaicStatisticsAsync(0, [probeRasterId], RasterMergeStrategy.Newest);
        var band = statistics.Should().ContainSingle().Which;
        band.Band.Should().Be(1);
        band.MinValue.Should().Be((double)valid.Min());
        band.MaxValue.Should().Be((double)valid.Max());
        band.MeanValue.Should().BeApproximately(expectedMean, 1e-9);
        band.StandardDeviation.Should().BeApproximately(expectedStdDev, 1e-9);
        band.ValidPixelCount.Should().Be(valid.Length, "the nodata cell is excluded from the statistics");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT min_value, max_value, mean_value, std_dev, valid_pixel_count
            FROM honua.raster_layer_statistics
            WHERE layer_id = 0 AND merge_strategy = 'Newest' AND band_number = 1
            """;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            (await reader.ReadAsync()).Should().BeTrue("the adopted table must persist the computed mosaic statistics");
            reader.GetDouble(0).Should().Be((double)valid.Min());
            reader.GetDouble(1).Should().Be((double)valid.Max());
            reader.GetDouble(2).Should().BeApproximately(expectedMean, 1e-9);
            reader.GetDouble(3).Should().BeApproximately(expectedStdDev, 1e-9);
            reader.GetInt64(4).Should().Be(valid.Length);
            (await reader.ReadAsync()).Should().BeFalse();
        }
    }

    [SkippableTheory]
    [InlineData(LateRasterStatisticsCase.IncompleteTableWithRasterExtension)]
    [InlineData(LateRasterStatisticsCase.CompleteTableWithoutRasterExtension)]
    [InlineData(LateRasterStatisticsCase.ProviderRootJournaledWithoutStatisticsRow)]
    public async Task CanonicalRunner_WhenUnjournaledRasterStatisticsTableIsNotAdoptable_FailsClosedWithoutMutation(
        LateRasterStatisticsCase scenario)
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the late-raster seed lane.");

        const string completeTable = """
            CREATE TABLE honua.raster_layer_statistics (
                layer_id INTEGER NOT NULL,
                merge_strategy VARCHAR(32) NOT NULL,
                raster_signature TEXT NOT NULL,
                band_number INTEGER NOT NULL,
                min_value DOUBLE PRECISION,
                max_value DOUBLE PRECISION,
                mean_value DOUBLE PRECISION,
                std_dev DOUBLE PRECISION,
                valid_pixel_count BIGINT,
                nodata_pixel_count BIGINT,
                computed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                PRIMARY KEY (layer_id, merge_strategy, raster_signature, band_number));
            """;

        var rasterAtBoot = scenario == LateRasterStatisticsCase.ProviderRootJournaledWithoutStatisticsRow;
        var connectionString = await postgres.CreateFreshDatabaseAsync(
            enablePostGis: true,
            enablePostGisRaster: rasterAtBoot);
        var guard = new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest);
        var runner = new PostgresDatabaseMigrationRunner(guard, ServerCoreSchemaMigrations.Manifest);
        var boot = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        boot.Successful.Should().BeTrue($"the test requires a clean first boot. Error: {boot.ErrorMessage}");

        switch (scenario)
        {
            case LateRasterStatisticsCase.IncompleteTableWithRasterExtension:
                await ExecuteAsync(connectionString, $"""
                    CREATE EXTENSION postgis_raster;
                    {completeTable}
                    ALTER TABLE honua.raster_layer_statistics DROP CONSTRAINT raster_layer_statistics_pkey;
                    """);
                break;
            case LateRasterStatisticsCase.CompleteTableWithoutRasterExtension:
                await ExecuteAsync(connectionString, completeTable);
                break;
            case LateRasterStatisticsCase.ProviderRootJournaledWithoutStatisticsRow:
                await ExecuteAsync(connectionString, $"""
                    DELETE FROM public.schema_versions
                    WHERE scriptname = '{PostgresCoreSchemaGuard.RasterLayerStatisticsMigration}';
                    """);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        (await CountTablesAsync(connectionString, "honua", "raster_layer_statistics")).Should().Be(1);
        var before = await CaptureStateAsync(connectionString);

        var plan = await runner.PlanMigrationsAsync(connectionString, typeof(Program).Assembly);
        plan.Successful.Should().BeFalse("only a complete table awaiting the provider root is adoptable");
        var planError = plan.Error.Should().BeOfType<DatabaseSchemaFloorException>().Which;
        planError.MigrationScript.Should().Be(PostgresCoreSchemaGuard.RasterLayerStatisticsMigration);
        planError.FailureKind.Should().Be(DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal);
        if (scenario == LateRasterStatisticsCase.IncompleteTableWithRasterExtension)
        {
            planError.Detail.Should().Contain("index raster_layer_statistics_pkey");
        }

        var restart = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        restart.Successful.Should().BeFalse();
        restart.Error.Should().BeOfType<DatabaseSchemaFloorException>();

        (await CaptureStateAsync(connectionString)).Should().Be(before,
            "a rejected adoption must neither create tables nor advance the journal");
    }

    public enum LateRasterStatisticsCase
    {
        IncompleteTableWithRasterExtension,
        CompleteTableWithoutRasterExtension,
        ProviderRootJournaledWithoutStatisticsRow,
    }

    private static void AssertLegacyAttachmentPlanBindings(DatabaseMigrationPlan plan, string configuredSchema)
    {
        plan.ScriptBindings.Should().HaveCount(2);
        var create = plan.ScriptBindings.Should().ContainSingle(binding =>
            binding.ScriptName == "Honua.Server.Migrations.002_CreateAttachmentsTable.sql").Which;
        var import = plan.ScriptBindings.Should().ContainSingle(binding =>
            binding.ScriptName == "Honua.Server.Migrations.125_AddImportedAttachmentIdentity.sql").Which;
        create.ResourceSha256.Should().Be("7c5097215c8472b33a1b7531f7e97ff2d7faecb37afaaa222d8fbf6ca5304884");
        create.RenderedSqlSha256.Should().Be("6290c949d23f9d63d80dadce8ccc447b2d73b633eb721e157cf8b8e965ba734f");
        import.ResourceSha256.Should().Be("95ad6ccadabe7a161d193b35a707a9ef206c7b703cf3bc1d6f9b825787c70f84");
        import.RenderedSqlSha256.Should().Be("1a9228a740276208ba303eff8a3802453be6d60e3923ace4eecfe171fed46e80");
        foreach (var binding in plan.ScriptBindings)
        {
            binding.ConfiguredSchema.Should().Be(configuredSchema);
            binding.PhysicalSchema.Should().Be("honua");
            binding.AttachmentsTable.Should().Be("\"honua\".attachments");
            binding.ImportCleanupTable.Should().Be("\"honua\".import_attachment_cleanup");
            binding.PreambleResourceName.Should().BeNull();
            binding.PreambleResourceSha256.Should().BeNull();
        }
    }

    private static async Task CreateRasterTablesWithoutJournalAsync(string connectionString)
    {
        await ExecuteAsync(connectionString, """
            CREATE EXTENSION postgis_raster;
            INSERT INTO honua.layers (layer_id, layer_name, table_name, geometry_type, srid)
            VALUES (0, 'Late raster layer', 'features', 'Point', 4326);
            """);
        string[] providerScripts =
        [
            PostgresCoreSchemaGuard.RasterTablesMigration,
            "Honua.Postgres.Migrations.002_AddRasterAcquisitionDate.sql",
            PostgresCoreSchemaGuard.RasterLayerStatisticsMigration,
            "Honua.Postgres.Migrations.004_CreateRasterSensorMetadata.sql",
            PostgresCoreSchemaGuard.RasterLateProvisioningMigration,
        ];
        foreach (var script in providerScripts)
        {
            string source;
            await using (var stream = typeof(PostgresRasterStore).Assembly.GetManifestResourceStream(script)!)
            using (var reader = new StreamReader(stream))
            {
                source = await reader.ReadToEndAsync();
            }

            await ExecuteAsync(connectionString, source.Replace("$HonuaSchema$", "honua", StringComparison.Ordinal));
        }
    }

    private static async Task<long> InsertProbeRasterAsync(string connectionString, int[][] pixels, int noData)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO honua.raster_data (layer_id, name, description, raster)
            VALUES (
                0,
                'late-raster-adoption-probe',
                'honua-server#4744 receipt',
                ST_SetValues(
                    ST_AddBand(
                        ST_MakeEmptyRaster(@width, @height, -122.5, 37.84, 0.001, -0.001, 0, 0, 4326),
                        '8BUI'::text,
                        @nodata,
                        @nodata),
                    1, 1, 1,
                    @pixels))
            RETURNING id
            """;
        command.Parameters.AddWithValue("width", pixels[0].Length);
        command.Parameters.AddWithValue("height", pixels.Length);
        command.Parameters.AddWithValue("nodata", (double)noData);
        var grid = new double[pixels.Length, pixels[0].Length];
        for (var row = 0; row < pixels.Length; row++)
        {
            for (var column = 0; column < pixels[row].Length; column++)
            {
                grid[row, column] = pixels[row][column];
            }
        }

        command.Parameters.AddWithValue("pixels", grid);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> CountTablesAsync(
        string connectionString,
        string schema,
        params string[] tables)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)::int
            FROM information_schema.tables
            WHERE table_schema = @schema
              AND table_name = ANY(@tables)
            """;
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("tables", tables);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteOrdinaryStoreOperationAsync(
        string connectionString,
        PostgresCoreSchemaGuard guard,
        StoreOperation operation)
    {
        var provider = new TestConnectionProvider(connectionString);
        switch (operation)
        {
            case StoreOperation.RasterStatisticsRead:
                var rasterStore = new PostgresRasterStore(
                    provider,
                    NullLogger<PostgresRasterStore>.Instance,
                    guard,
                    schemaName: "honua");
                await rasterStore.GetMosaicStatisticsAsync(1, [1], RasterMergeStrategy.Newest);
                return;

            case StoreOperation.MetadataRead:
                var metadataStore = new PostgresMetadataV2GraphStore(
                    provider,
                    environment: "dr-restore",
                    schemaName: "honua",
                    schemaGuard: guard);
                await metadataStore.GetCurrentAsync();
                return;

            case StoreOperation.RasterImportWrite:
                var filePath = Path.Join(Path.GetTempPath(), $"honua-schema-floor-{Guid.NewGuid():N}.png");
                try
                {
                    await File.WriteAllBytesAsync(filePath, Convert.FromBase64String(
                        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
                    var importService = new PostgresRasterImportService(
                            provider,
                            new StubCrsDetectionService(),
                            NullLogger<PostgresRasterImportService>.Instance,
                            guard,
                            schemaName: "honua");
                    await importService.ImportAsync(new RasterImportRequest
                    {
                        LayerId = 1,
                        Name = "schema-floor-probe",
                        FilePath = filePath,
                        FileName = Path.GetFileName(filePath),
                        Format = SupportedRasterFormat.PngWorldFile,
                        Srid = 4326,
                        WorldFileContent = "1\n0\n0\n-1\n0.5\n0.5",
                        TileZoomLevels = [],
                        OverviewFactors = [],
                    });
                }
                finally
                {
                    File.Delete(filePath);
                }

                return;

            case StoreOperation.SensorThingsRead:
                var observationStore = new PostgresObservationStore(provider, guard, ServerCoreSchemaMigrations.Manifest);
                await observationStore.QueryEntitiesAsync("Things", new SensorThingsEntityQuery(null, [], "d.id ASC", 0, 1), CancellationToken.None);
                return;

            case StoreOperation.MetadataReleasePackageRead:
                var releasePackageStore = new PostgresMetadataReleasePackageStore(provider, guard);
                await releasePackageStore.GetAsync(Guid.Empty, CancellationToken.None);
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }

    private static async Task<string> CaptureStateAsync(string connectionString, string schemaName = "honua")
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT jsonb_build_object(
                'schema_exists', to_regnamespace(@schema) IS NOT NULL,
                'tables', COALESCE((
                    SELECT jsonb_agg(c.relname ORDER BY c.relname)
                    FROM pg_catalog.pg_class c
                    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = @schema AND c.relkind IN ('r', 'p')
                ), '[]'::jsonb),
                'provenance_column_contracts', COALESCE((
                    SELECT jsonb_agg(jsonb_build_object('name', a.attname,
                        'type', format_type(a.atttypid, a.atttypmod), 'notnull', a.attnotnull,
                        'default', pg_get_expr(d.adbin, d.adrelid)) ORDER BY a.attname)
                    FROM pg_catalog.pg_class c
                    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
                    LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
                    WHERE n.nspname = @schema AND c.relname = 'raster_tiles'
                      AND a.attnum > 0 AND NOT a.attisdropped
                      AND a.attname IN ('renderer_version', 'renderer_payload_sha256')
                ), '[]'::jsonb),
                'journal', COALESCE((
                    SELECT jsonb_agg(scriptname ORDER BY scriptname)
                    FROM public.schema_versions
                ), '[]'::jsonb),
                'storage', COALESCE((
                    SELECT jsonb_agg(c.relname || '.' || a.attname || '=' || a.attstorage::text ORDER BY c.relname, a.attname)
                    FROM pg_catalog.pg_class c
                    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
                    WHERE n.nspname = @schema
                      AND a.attnum > 0
                      AND NOT a.attisdropped
                ), '[]'::jsonb)
            )::text;
            """;
        command.Parameters.AddWithValue("schema", schemaName);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private enum StoreOperation
    {
        RasterStatisticsRead,
        MetadataRead,
        RasterImportWrite,
        SensorThingsRead,
        MetadataReleasePackageRead,
    }

    private sealed class TestConnectionProvider(string connectionString) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => connectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
            => operation();
    }

    private sealed class StubCrsDetectionService : ICrsDetectionService
    {
        public Task<int?> DetectFromPrjAsync(string prjContent, CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(null);

        public Task<int?> DetectFromWktAsync(string wktContent, CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(null);

        public int? DetectFromEpsgCode(string epsgCode) => null;

        public Task<int?> DetectFromGeoJsonCrsAsync(string crsObject, CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(null);

        public Task<int?> DetectFromShapefilePrjAsync(string shapefilePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(null);

        public Task<bool> ValidateSridAsync(int srid, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
