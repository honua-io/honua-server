// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp.Engine;
using FluentAssertions;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Server.Startup;
using Honua.TestKit;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Honua.CloudIntegration.Tests;

public sealed partial class CoreSchemaDivergenceGuardTests
{
    private static readonly string[] VectorSeedCreationScripts =
    [
        "src/Honua.Server/Migrations/001_CreateHonuaSchema.sql",
        "src/Honua.Server/Migrations/031_CreateMetadataV2Snapshot.sql",
        "src/Honua.Server/Migrations/034_CreateMetadataV2ReleasePackages.sql",
        "src/Honua.Server/Migrations/059_CreateSensorThings.sql",
    ];

    [Fact]
    public void Normalize_PublicSchema_PreservesPostGisReferencesAndNormalizesHonuaObjects()
    {
        PostgresSeedSchemaContract.Normalize("""["public.geometry", false, "", "", null, null]""", "public")
            .Should().Be("""["public.geometry", false, "", "", null, null]""");
        PostgresSeedSchemaContract.Normalize("""["public.raster", true, "", "", null, null]""", "public")
            .Should().Be("""["public.raster", true, "", "", null, null]""");
        PostgresSeedSchemaContract.Normalize("""["integer", false, "", "s", "public.st_numbands(raster)", null]""", "public")
            .Should().Be("""["integer", false, "", "s", "public.st_numbands(raster)", null]""");
        PostgresSeedSchemaContract.Normalize(
            """["CREATE INDEX idx_raster_data_envelope ON public.raster_data USING gist (public.st_envelope(raster))", true, true]""",
            "public")
            .Should().Be("""["CREATE INDEX idx_raster_data_envelope ON $schema$.raster_data USING gist (public.st_envelope(raster))", true, true]""");
        PostgresSeedSchemaContract.Normalize(
            """["bigint", true, "", "", "nextval('public.raster_data_id_seq'::regclass)", null]""",
            "public")
            .Should().Be("""["bigint", true, "", "", "nextval('$schema$.raster_data_id_seq'::regclass)", null]""");
        PostgresSeedSchemaContract.Normalize("""["r", "p", false, false, null, "DEFAULT", "\"public\".sta_observation"]""", "public")
            .Should().Be("""["r", "p", false, false, null, "DEFAULT", "$schema$.sta_observation"]""");
    }

    [SkippableFact]
    public async Task SeedAdoptionContract_PublicSchema_PreservesPostGisTypesAndMatchesAdoption()
    {
        Skip.IfNot(postgres.Available, "Docker/PostgreSQL is not available for the seeded-schema lane.");
        var connectionString = await CreateVectorPublicSeedDatabaseAsync();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        var actual = await PostgresSeedSchemaContract.ReadAsync(connection, "public", CancellationToken.None);

        actual[("features", "column geometry")]
            .Should().Be(PostgresSeedSchemaContract.Definitions[("features", "column geometry")]);
        actual[("layers", "column extent")]
            .Should().Be(PostgresSeedSchemaContract.Definitions[("layers", "column extent")]);
        actual[("features", "index idx_features_geography")]
            .Should().Be(PostgresSeedSchemaContract.Definitions[("features", "index idx_features_geography")]);
        const string metadataFk = "constraint FOREIGN KEY (environment, revision) REFERENCES $schema$.metadata_v2_snapshots(environment, revision) ON DELETE RESTRICT";
        actual[("metadata_v2_current", metadataFk)]
            .Should().Be(PostgresSeedSchemaContract.Definitions[("metadata_v2_current", metadataFk)]);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Database:Schema"] = "public" }).Build();
        await new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration)
            .VerifyFirstMigrationAdoptionAsync(connection);
    }

    private async Task<string> CreateVectorPublicSeedDatabaseAsync()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(await postgres.CreateFreshDatabaseAsync())
        {
            Pooling = false,
        }.ConnectionString;
        await ExecuteAsync(connectionString, "CREATE EXTENSION postgis;");

        foreach (var path in VectorSeedCreationScripts)
        {
            var sql = await File.ReadAllTextAsync(RepositoryPaths.Resolve(path.Split('/')));
            if (path.EndsWith("001_CreateHonuaSchema.sql", StringComparison.Ordinal))
            {
                sql = FeatureStoreSchemaScriptProvider.Render(
                    new SqlScript(ServerCoreSchemaMigrations.Manifest.InitialSchemaMigration, sql)).Contents;
            }

            await ExecuteAsync(connectionString, sql.Replace("$HonuaSchema$", "\"public\"", StringComparison.Ordinal));
        }

        return connectionString;
    }
}
