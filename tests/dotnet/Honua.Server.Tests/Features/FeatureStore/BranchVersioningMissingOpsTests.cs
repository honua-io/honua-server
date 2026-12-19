// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Server.Tests.Features.FeatureStore;

[Collection("Database")]
[Protocol(TestProtocols.TestQuality)]
public sealed partial class BranchVersioningMissingOpsTests : IClassFixture<PrivateDatabaseFixtureAdapter>, IAsyncLifetime
{
    private const int PointsLayerId = 92001;
    private const int SecondaryLayerId = 92002;
    private static readonly GeometryFactory _geometryFactory = new(new PrecisionModel(), 4326);
    private static readonly WKBWriter _wkbWriter = new();

    private readonly PrivateDatabaseFixtureAdapter _fixture;
    private readonly string _schema;

    public BranchVersioningMissingOpsTests(PrivateDatabaseFixtureAdapter fixture)
    {
        _fixture = fixture;
        _schema = $"test_bv_ops_{Guid.NewGuid():N}";
    }

    public async Task InitializeAsync()
    {
        await _fixture.CreateSchemaUnderLockAsync(_schema);
        var result = await _fixture.RunEmbeddedMigrationsUnderLockAsync(
            _schema,
            Assembly.GetAssembly(typeof(Program))!);
        result.Successful.Should().BeTrue(result.Error?.ToString());

        await _fixture.ApplyGlobalSeedSqlAsync($"""
            INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, geometry_type, srid)
            VALUES ({PointsLayerId}, 'BV Ops Points', '{_schema}', 'features', 'Point', 4326),
                   ({SecondaryLayerId}, 'BV Ops Secondary', '{_schema}', 'features', 'Point', 4326)
            ON CONFLICT (layer_id) DO UPDATE SET srid = EXCLUDED.srid;
            """);
        await _fixture.SeedIsolatedLayerCatalogAsync(
            _schema,
            (PointsLayerId, "BV Ops Points", "Point"),
            (SecondaryLayerId, "BV Ops Secondary", "Point"));
    }

    public Task DisposeAsync() => _fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task GetDifferencesAsync_FiltersTypesLayersMomentAndPaginates()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var baseA = await store.CreateAsync(PointsLayerId, BuildFeature("BaseA", 1, 1), CancellationToken.None);
        var baseB = await store.CreateAsync(PointsLayerId, BuildFeature("BaseB", 2, 2), CancellationToken.None);
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"Diff{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildFeature("Inserted", 3, 3)],
            updates: [BuildFeature("UpdatedA", 1.5, 1.5, baseA.Id)],
            deletes: [baseB.Id],
            versionContext: ctx), CancellationToken.None);
        await store.ApplyEditsAsync(SecondaryLayerId, FeatureEditBatch.Create(
            creates: [BuildFeature("SecondaryInsert", 4, 4)],
            versionContext: ctx), CancellationToken.None);

        var all = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = version.VersionId,
            Limit = 2,
            Offset = 0,
        }, CancellationToken.None);

        all.TotalCount.Should().Be(4);
        all.Differences.Should().HaveCount(2);
        all.ExceededTransferLimit.Should().BeTrue();

        var pageTwo = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = version.VersionId,
            Limit = 2,
            Offset = 2,
        }, CancellationToken.None);
        pageTwo.Differences.Should().HaveCount(2);
        pageTwo.ExceededTransferLimit.Should().BeFalse();

        var updatesAndDeletes = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = version.VersionId,
            LayerIds = [PointsLayerId],
            DifferenceTypes = VersionDifferenceTypes.Updates | VersionDifferenceTypes.Deletes,
        }, CancellationToken.None);
        updatesAndDeletes.TotalCount.Should().Be(2);
        updatesAndDeletes.Differences.Should().Contain(d => d.ObjectId == baseA.Id
            && d.DifferenceType == VersionDifferenceType.Update
            && d.AttributesJson != null && d.AttributesJson.Contains("UpdatedA")
            && d.BaseAttributesJson != null && d.BaseAttributesJson.Contains("BaseA"));
        updatesAndDeletes.Differences.Should().Contain(d => d.ObjectId == baseB.Id
            && d.DifferenceType == VersionDifferenceType.Delete
            && d.BaseAttributesJson != null && d.BaseAttributesJson.Contains("BaseB"));

        var maxGen = all.Differences.Concat(pageTwo.Differences).Max(d => d.BranchGeneration);
        var sinceMax = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = version.VersionId,
            FromMoment = maxGen,
        }, CancellationToken.None);
        sinceMax.TotalCount.Should().Be(0);

        var emptyLayers = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = version.VersionId,
            LayerIds = [],
        }, CancellationToken.None);
        emptyLayers.TotalCount.Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task GetDifferencesAsync_InvalidBounds_ThrowsArgumentOutOfRangeException()
    {
        var manager = CreateVersionManager();
        var id = Guid.NewGuid();

        await FluentActions.Awaiting(() => manager.GetDifferencesAsync(
            new VersionDifferencesRequest { VersionId = id, FromMoment = -1 }))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => manager.GetDifferencesAsync(
            new VersionDifferencesRequest { VersionId = id, Offset = -1 }))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => manager.GetDifferencesAsync(
            new VersionDifferencesRequest { VersionId = id, Limit = 0 }))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task RestoreRowsAsync_RestoresDeletedUpdatedAndInsertedRows()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var toUpdate = await store.CreateAsync(PointsLayerId, BuildFeature("OrigUpd", 1, 1), CancellationToken.None);
        var toDelete = await store.CreateAsync(PointsLayerId, BuildFeature("OrigDel", 2, 2), CancellationToken.None);
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"Restore{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);
        var ctx = VersionContext.ForVersion(version);

        var edit = await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildFeature("BranchOnly", 3, 3)],
            updates: [BuildFeature("BranchUpd", 1.5, 1.5, toUpdate.Id)],
            deletes: [toDelete.Id],
            versionContext: ctx), CancellationToken.None);
        var createdId = edit.CreatedIds[0];

        var result = await manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows =
            [
                new VersionRowTarget(PointsLayerId, toUpdate.Id),
                new VersionRowTarget(PointsLayerId, toDelete.Id),
                new VersionRowTarget(PointsLayerId, createdId),
                new VersionRowTarget(PointsLayerId, 999999),
            ],
            CallerOwner = "alice",
        }, CancellationToken.None);

        result.RestoredCount.Should().Be(3);
        result.Outcomes.Should().Contain(o => o.ObjectId == 999999 && !o.Restored && o.Reason == "not_modified");

        var branchRows = await store.QueryAsync(PointsLayerId, new FeatureQuery { VersionContext = ctx }, CancellationToken.None);
        branchRows.Items.Select(NameOf).Should().BeEquivalentTo(["OrigUpd", "OrigDel"]);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task RestoreRowsAsync_WhenDefaultDeletedOrDiverged_PreservesBaseImage()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var deletedBoth = await store.CreateAsync(PointsLayerId, BuildFeature("BaseDeleted", 5, 5), CancellationToken.None);
        var diverged = await store.CreateAsync(PointsLayerId, BuildFeature("BaseDiverged", 6, 6), CancellationToken.None);
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"RestoreBase{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            updates: [BuildFeature("BranchDiverged", 6.5, 6.5, diverged.Id)],
            deletes: [deletedBoth.Id],
            versionContext: ctx), CancellationToken.None);

        await store.DeleteAsync(PointsLayerId, deletedBoth.Id, CancellationToken.None);
        await store.UpdateAsync(PointsLayerId, BuildFeature("DefaultDiverged", 6.9, 6.9, diverged.Id), CancellationToken.None);

        var result = await manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows =
            [
                new VersionRowTarget(PointsLayerId, deletedBoth.Id),
                new VersionRowTarget(PointsLayerId, diverged.Id),
            ],
        }, CancellationToken.None);

        result.RestoredCount.Should().Be(2);
        var branchRows = await store.QueryAsync(PointsLayerId, new FeatureQuery { VersionContext = ctx }, CancellationToken.None);
        branchRows.Items.Select(NameOf).Should().BeEquivalentTo(["BaseDeleted", "BaseDiverged"]);

        await FluentActions.Awaiting(() => manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows = [new VersionRowTarget(PointsLayerId, diverged.Id)],
            Moment = version.CommonAncestorGeneration + 12345,
        })).Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task NoOpVersionManager_ReturnsEmptyForReads_AndThrowsForMutations()
    {
        var noop = new NoOpVersionManager();
        var id = Guid.NewGuid();

        var diffs = await noop.GetDifferencesAsync(new VersionDifferencesRequest { VersionId = id, FromMoment = 7 });
        diffs.FromMoment.Should().Be(7);
        diffs.TotalCount.Should().Be(0);
        diffs.Differences.Should().BeEmpty();
        (await noop.GetActiveSessionsAsync(id)).Should().BeEmpty();

        await FluentActions.Awaiting(() => noop.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = id,
            Rows = [new VersionRowTarget(1, 1)],
        })).Should().ThrowAsync<NotSupportedException>();
        await FluentActions.Awaiting(() => noop.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = id,
            Mode = VersionSessionMode.Edit,
            Owner = "alice",
        })).Should().ThrowAsync<NotSupportedException>();
        await FluentActions.Awaiting(() => noop.StopSessionAsync(new VersionStopSessionRequest
        {
            VersionId = id,
            Mode = VersionSessionMode.Edit,
            Owner = "alice",
        })).Should().ThrowAsync<NotSupportedException>();
        await FluentActions.Awaiting(() => noop.PurgeLockAsync(new VersionPurgeLockRequest(id, "admin")))
            .Should().ThrowAsync<NotSupportedException>();
    }

    private static string NameOf(Feature feature)
        => feature.Attributes.TryGetValue("name", out var value) ? value?.ToString() ?? string.Empty : string.Empty;

    private static Feature BuildFeature(string name, double x, double y, long id = 0)
    {
        var point = _geometryFactory.CreatePoint(new Coordinate(x, y));
        point.SRID = 4326;
        return new Feature
        {
            Id = id,
            Geometry = _wkbWriter.Write(point),
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", name),
        };
    }

    private PostgresFeatureStoreRefactored CreateFeatureStore()
    {
        var connectionProvider = new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema);
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new Microsoft.Extensions.ObjectPool.StringBuilderPooledObjectPolicy());
        var dictionaryPool = poolProvider.Create(new DictionaryPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var cacheManager = new FeatureCacheManager(connectionProvider, NullLogger<FeatureCacheManager>.Instance, _schema);
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor, _schema);
        var dataAccess = new FeatureDataAccess(new FeatureDataAccessDependencies(
            connectionProvider,
            geometryProcessor,
            cacheManager,
            dictionaryPool,
            StatementCache: null,
            Logger: NullLogger<FeatureDataAccess>.Instance,
            PerformanceOptions: null,
            LimitsOptions: null,
            PerformanceMonitor: null,
            SchemaName: _schema));

        return new PostgresFeatureStoreRefactored(
            queryBuilder,
            dataAccess,
            cacheManager,
            connectionProvider,
            dictionaryPool,
            connectionEncryptionService: null,
            filterExpressionService: null);
    }

    private PostgresVersionManager CreateVersionManager()
        => new(new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema), _schema);

    private async Task<NpgsqlConnection> OpenSchemaConnectionAsync()
    {
        var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SET search_path TO {_schema}, public;";
        await cmd.ExecuteNonQueryAsync();
        return connection;
    }
}
