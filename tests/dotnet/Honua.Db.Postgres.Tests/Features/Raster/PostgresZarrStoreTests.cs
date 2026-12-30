// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Npgsql;
using TestOperations = Honua.TestKit.Constants.Operations;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
[Protocol(ProtocolNames.TestQuality)]
public sealed class PostgresZarrStoreTests(PostgresFixture fixture)
{
    private const int LayerId = 8491;

    [IntegrationTest]
    [Operation(TestOperations.Query)]
    public async Task RegisterAndGet_AcrossFreshStoreInstances_SurvivesRestartAndKeepsCloudRasterCatalogEmpty()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresZarrStoreTests));
        try
        {
            await CreateBaseLayerSchemaAsync(schema);
            await CreateMultidimCatalogAsync(schema);
            await CreateCloudRasterCatalogAsync(schema);
            await ApplyZarrMigrationAsync(schema);
            var firstStore = CreateStore(schema);
            var created = await firstStore.RegisterAsync(CreateRequest());
            var metadata = CreateMetadataWithAllFillValueKinds();

            (await firstStore.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, metadata))).Should().BeTrue();

            // Simulate process restart with a brand-new store instance over the same PostgreSQL schema.
            var restartedStore = CreateStore(schema);
            var loaded = await restartedStore.GetAsync(created.Id);
            AssertLoadedRegistration(loaded, metadata);

            (await restartedStore.ListByLayerAsync(LayerId)).Should().ContainSingle()
                .Which.Id.Should().Be(created.Id);

            await using var conn = await fixture.DataSource.OpenConnectionAsync();
            await using var countCmd = new NpgsqlCommand($"SELECT count(*) FROM \"{schema}\".cloud_raster_catalog", conn);
            ((long)(await countCmd.ExecuteScalarAsync())!).Should().Be(0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static void AssertLoadedRegistration(ZarrRegistration? loaded, ZarrStoreMetadata metadata)
    {
        loaded.Should().NotBeNull();
        loaded!.LayerId.Should().Be(LayerId);
        loaded.Name.Should().Be("Sea surface temperature");
        loaded.Description.Should().Be("Hourly v3 store");
        loaded.Provider.Should().Be(CloudStorageProvider.AwsS3);
        loaded.Bucket.Should().Be("climate-bucket");
        loaded.RootPath.Should().Be("sst/v3.zarr");
        loaded.MetadataScannedAt.Should().NotBeNull();
        loaded.Metadata.Should().NotBeNull();
        loaded.Metadata!.Srid.Should().Be(4326);
        loaded.Metadata.Arrays.Should().HaveCount(metadata.Arrays.Length);
        AssertAllFillValues(loaded.Metadata.Arrays);
        loaded.Metadata.Arrays[1].Packing.Should().Be(new ZarrPacking(0.01, 273.15));
        loaded.Metadata.Arrays.Where((_, index) => index != 1).Should().OnlyContain(array => array.Packing == null);
    }

    private static void AssertAllFillValues(ZarrArrayMetadata[] arrays)
    {
        AssertExactFillValue(arrays[0].FillValue, true);
        AssertExactFillValue(arrays[1].FillValue, -42L);
        AssertExactFillValue(arrays[2].FillValue, 12345UL);
        arrays[3].FillValue.Should().BeOfType<float>()
            .Which.Should().Be(float.PositiveInfinity);
        BitConverter.SingleToUInt32Bits((float)arrays[4].FillValue!)
            .Should().Be(0x7fc00000u);
        arrays[5].FillValue.Should().BeOfType<double>()
            .Which.Should().Be(double.NegativeInfinity);
        arrays[6].FillValue.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(TestOperations.Query)]
    public async Task Migration_AppliedTwiceOnFreshAndExistingMultidimSchema_IsIdempotent()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresZarrStoreTests));
        try
        {
            await CreateBaseLayerSchemaAsync(schema);
            await CreateMultidimCatalogAsync(schema);
            await ApplyZarrMigrationAsync(schema);
            await ApplyZarrMigrationAsync(schema);

            var store = CreateStore(schema);
            var created = await store.RegisterAsync(CreateRequest());
            (await store.GetAsync(created.Id)).Should().NotBeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(TestOperations.Query)]
    public async Task Migration_AppliedTwiceOnFreshSchema_IsIdempotentAndCreatesRootVersionColumn()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresZarrStoreTests));
        try
        {
            await CreateBaseLayerSchemaAsync(schema);
            await ApplyZarrMigrationAsync(schema);
            await ApplyZarrMigrationAsync(schema);

            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand("""
                SELECT count(*) FROM information_schema.columns
                WHERE table_schema = @schema AND table_name = 'zarr_store_catalog' AND column_name = 'root_version'
                """, connection);
            command.Parameters.AddWithValue("schema", schema);
            ((long)(await command.ExecuteScalarAsync())!).Should().Be(1);
            var store = CreateStore(schema);
            var created = await store.RegisterAsync(CreateRequest());
            (await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, null, "etag-v1"))).Should().BeTrue();
            (await store.GetAsync(created.Id))!.RootVersion.Should().Be("etag-v1");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(TestOperations.TestInfrastructure)]
    public void AddPostgresRasterStore_ResolvingZarrStore_LogsActivePostgresImplementation()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var logs = Substitute.For<ILoggerProvider>();
        logs.CreateLogger(Arg.Any<string>()).Returns(logger);
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddSingleton(fixture.DataSource);
        services.AddPostgresRasterStore();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IZarrStore>().Should().BeOfType<PostgresZarrStore>();
        logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments()[2]?.ToString())
            .Should().Contain("Active IZarrStore implementation: PostgresZarrStore");
    }

    [IntegrationTest]
    [Operation(TestOperations.Query)]
    public async Task RegisterUpdateUnregister_DuplicateAndMissingIds_BehaveConsistently()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresZarrStoreTests));
        try
        {
            await CreateBaseLayerSchemaAsync(schema);
            await ApplyZarrMigrationAsync(schema);
            var store = CreateStore(schema);
            var created = await store.RegisterAsync(CreateRequest());

            Func<Task> duplicate = () => store.RegisterAsync(CreateRequest());
            await duplicate.Should().ThrowAsync<InvalidOperationException>();

            (await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id + 999, CreateMetadataWithAllFillValueKinds())))
                .Should().BeFalse();

            (await store.UnregisterAsync(created.Id)).Should().BeTrue();
            (await store.UnregisterAsync(created.Id)).Should().BeFalse();
            (await store.GetAsync(created.Id)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(TestOperations.Query)]
    public async Task InvalidateMetadataIfRootVersionChangedAsync_NewVersion_ClearsStaleCachedMetadata()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresZarrStoreTests));
        try
        {
            await CreateBaseLayerSchemaAsync(schema);
            await ApplyZarrMigrationAsync(schema);
            var store = CreateStore(schema);
            var created = await store.RegisterAsync(CreateRequest());
            (await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, CreateMetadataWithAllFillValueKinds()))).Should().BeTrue();

            (await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, null, "etag-v1"))).Should().BeTrue();
            var afterFirstVersion = await store.GetAsync(created.Id);
            afterFirstVersion!.Metadata.Should().BeNull();
            afterFirstVersion.MetadataScannedAt.Should().BeNull();

            (await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, CreateMetadataWithAllFillValueKinds(), "etag-v1"))).Should().BeTrue();
            (await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, "etag-v1", "etag-v1"))).Should().BeFalse();
            (await store.GetAsync(created.Id))!.Metadata.Should().NotBeNull();

            (await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, "etag-v1", "etag-v2"))).Should().BeTrue();
            var invalidated = await store.GetAsync(created.Id);
            invalidated!.Metadata.Should().BeNull();
            invalidated.MetadataScannedAt.Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(TestOperations.Query)]
    public async Task UpdateMetadataAsync_WithStaleRootVersion_ReturnsFalseAndPreservesNewerMetadata()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresZarrStoreTests));
        try
        {
            await CreateBaseLayerSchemaAsync(schema);
            await ApplyZarrMigrationAsync(schema);
            var store = CreateStore(schema);
            var created = await store.RegisterAsync(CreateRequest());
            var staleMetadata = CreateMetadataWithAllFillValueKinds() with { PrimaryVariable = "stale-v1" };
            var newerMetadata = CreateMetadataWithAllFillValueKinds() with { PrimaryVariable = "current-v2" };

            await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, null, "etag-v1"));
            await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, "etag-v1", "etag-v2"));
            (await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, newerMetadata, "etag-v2"))).Should().BeTrue();

            var staleApplied = await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, staleMetadata, "etag-v1"));

            staleApplied.Should().BeFalse();
            (await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, null, "etag-v1"))).Should().BeFalse();
            var loaded = await store.GetAsync(created.Id);
            loaded!.RootVersion.Should().Be("etag-v2");
            loaded.Metadata!.PrimaryVariable.Should().Be("current-v2");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(TestOperations.Query)]
    public async Task InvalidateMetadataIfRootVersionChangedAsync_RetainsPriorMetadataAcrossFailedRefreshUntilNextUpdate()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresZarrStoreTests));
        try
        {
            await CreateBaseLayerSchemaAsync(schema);
            await ApplyZarrMigrationAsync(schema);
            var store = CreateStore(schema);
            var created = await store.RegisterAsync(CreateRequest());
            var derivedMetadata = CreateMetadataWithAllFillValueKinds() with
            {
                Axes = [new ZarrAxis("level", 3, [100d, 500d, 1000d], 100d, 1000d, "hPa")],
                EnrichedFromSource = true,
            };

            await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, null, "etag-v1"));
            await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, derivedMetadata, "etag-v1"));

            (await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, "etag-v1", "etag-v2"))).Should().BeTrue();
            var invalidated = await store.GetAsync(created.Id);
            invalidated!.Metadata.Should().BeNull();
            invalidated.RetainedMetadata.Should().NotBeNull();
            invalidated.RetainedMetadata!.Axes.Should().ContainSingle().Which.Name.Should().Be("level");
            invalidated.RetainedMetadata.EnrichedFromSource.Should().BeTrue();

            (await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, "etag-v2", "etag-v3"))).Should().BeTrue();
            var invalidatedAgain = await store.GetAsync(created.Id);
            invalidatedAgain!.Metadata.Should().BeNull();
            invalidatedAgain.RetainedMetadata!.Axes.Should().ContainSingle().Which.Name.Should().Be("level");

            (await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, derivedMetadata, "etag-v3"))).Should().BeTrue();
            var recovered = await store.GetAsync(created.Id);
            recovered!.Metadata.Should().NotBeNull();
            recovered.RetainedMetadata.Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private PostgresZarrStore CreateStore(string schema)
        => new(fixture.DataSource, NullLogger<PostgresZarrStore>.Instance, schema);

    private static ZarrRegistrationRequest CreateRequest() => new()
    {
        LayerId = LayerId,
        Name = "Sea surface temperature",
        Description = "Hourly v3 store",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "climate-bucket",
        RootPath = "sst/v3.zarr"
    };

    private static ZarrStoreMetadata CreateMetadataWithAllFillValueKinds() => new(
        ZarrFormatVersion.V3,
        4326,
        new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
        [
            CreateArray("flag", "b1", true),
            CreateArray("signed", "i8", -42L) with { Packing = new ZarrPacking(0.01, 273.15) },
            CreateArray("unsigned", "u8", 12345UL),
            CreateArray("posinf", "f4", float.PositiveInfinity),
            CreateArray("qnan", "f4", BitConverter.Int32BitsToSingle(0x7fc00000)),
            CreateArray("neginf", "f8", double.NegativeInfinity),
            CreateArray("undef", "f4", null)
        ],
        "flag",
        "x",
        "y",
        "time",
        new TemporalExtent(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), 24),
        [new ZarrAxis("x", 10, null, -180, 180, "degrees_east")],
        YAxisAscending: true);

    private static ZarrArrayMetadata CreateArray(string name, string dataType, object? fillValue) => new(
        name,
        ZarrFormatVersion.V3,
        name,
        [10, 10],
        [5, 5],
        dataType,
        "C",
        "gzip",
        fillValue,
        ["y", "x"],
        ZarrChunkKeyEncoding.V3Default);

    private static void AssertExactFillValue(object? actual, object expected)
    {
        actual.Should().BeOfType(expected.GetType());
        actual.Should().Be(expected);
    }

    private Task CreateBaseLayerSchemaAsync(string schema)
        => ExecuteAsync(schema, $"""
            CREATE TABLE "{schema}".layers (
                layer_id INTEGER PRIMARY KEY
            );
            INSERT INTO "{schema}".layers (layer_id) VALUES ({LayerId});
            """);

    private Task CreateMultidimCatalogAsync(string schema)
        => ExecuteAsync(schema, $"""
            CREATE TABLE IF NOT EXISTS "{schema}".multidim_coverage_catalog (
                id BIGSERIAL PRIMARY KEY,
                layer_id INTEGER NOT NULL REFERENCES "{schema}".layers(layer_id) ON DELETE CASCADE
            );
            """);

    private Task CreateCloudRasterCatalogAsync(string schema)
        => ExecuteAsync(schema, $"""
            CREATE TABLE IF NOT EXISTS "{schema}".cloud_raster_catalog (
                id BIGSERIAL PRIMARY KEY,
                layer_id INTEGER NOT NULL
            );
            """);

    private async Task ApplyZarrMigrationAsync(string schema)
    {
        var path = RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "270_CreateZarrStoreCatalog.sql");
        var sql = (await File.ReadAllTextAsync(path))
            .Replace("$HonuaSchema$", $"\"{schema}\"", StringComparison.Ordinal);
        await ExecuteAsync(schema, sql);
    }

    private async Task ExecuteAsync(string schema, string sql)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var setPath = new NpgsqlCommand($"SET search_path TO \"{schema}\", public", connection);
        await setPath.ExecuteNonQueryAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
