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
        var (version, baseA, baseB) = await SeedDifferenceScenarioAsync(store, manager);

        var all = await AssertDifferencesPaginationAsync(manager, version.VersionId);
        await AssertUpdatesAndDeletesFilterAsync(manager, version.VersionId, (baseA.Id, baseB.Id));

        var maxGen = all.Max(d => d.BranchGeneration);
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
    public async Task GetDifferencesAndSessions_AfterVersionedEdits_AdvanceMomentAndReplayEmpty()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var (version, _, _) = await SeedDifferenceScenarioAsync(store, manager);

        var diffs = await manager.GetDifferencesAsync(
            new VersionDifferencesRequest { VersionId = version.VersionId }, CancellationToken.None);

        diffs.Differences.Should().HaveCount(4);
        var maxEditGen = diffs.Differences.Max(d => d.BranchGeneration);
        maxEditGen.Should().BeGreaterThan(version.BranchGeneration);
        diffs.ToMoment.Should().BeGreaterThanOrEqualTo(maxEditGen);

        var replay = await manager.GetDifferencesAsync(
            new VersionDifferencesRequest { VersionId = version.VersionId, FromMoment = diffs.ToMoment },
            CancellationToken.None);
        replay.TotalCount.Should().Be(0);
        replay.Differences.Should().BeEmpty();

        var readSession = await manager.StartSessionAsync(
            new VersionSessionRequest { VersionId = version.VersionId, Mode = VersionSessionMode.Read, Owner = "alice" },
            CancellationToken.None);
        readSession.Moment.Should().BeGreaterThanOrEqualTo(maxEditGen);

        var editSession = await manager.StartSessionAsync(
            new VersionSessionRequest { VersionId = version.VersionId, Mode = VersionSessionMode.Edit, Owner = "alice" },
            CancellationToken.None);
        editSession.Moment.Should().BeGreaterThanOrEqualTo(maxEditGen);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task GetDifferencesAsync_EditsCommitOutOfGenerationOrder_ContinuationReturnsTheLateEdit()
    {
        const long lateObjectId = 990001;
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var (version, _, _) = await SeedDifferenceScenarioAsync(store, manager);

        await using var lateWriter = await OpenSchemaConnectionAsync();
        await using var lateTransaction = await lateWriter.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO honua.version_edits (version_id, layer_id, objectid, operation, attributes)
            VALUES ($1, $2, $3, 1, '{"name":"Late"}'::jsonb)
            """, lateWriter, lateTransaction))
        {
            insert.Parameters.AddWithValue(version.VersionId);
            insert.Parameters.AddWithValue(PointsLayerId);
            insert.Parameters.AddWithValue(lateObjectId);
            await insert.ExecuteNonQueryAsync();
        }

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildFeature("CommittedFirst", (5, 5))],
            versionContext: VersionContext.ForVersion(version)), CancellationToken.None);

        var beforeLateCommit = await manager.GetDifferencesAsync(
            new VersionDifferencesRequest { VersionId = version.VersionId }, CancellationToken.None);
        await lateTransaction.CommitAsync();
        var continuation = await manager.GetDifferencesAsync(
            new VersionDifferencesRequest { VersionId = version.VersionId, FromMoment = beforeLateCommit.ToMoment },
            CancellationToken.None);

        beforeLateCommit.Differences.Should().HaveCount(5);
        continuation.Differences.Should().Contain(difference => difference.ObjectId == lateObjectId);
    }

    private static async Task<(GdbVersion Version, Feature BaseA, Feature BaseB)> SeedDifferenceScenarioAsync(
        PostgresFeatureStoreRefactored store,
        PostgresVersionManager manager)
    {
        var baseA = await store.CreateAsync(PointsLayerId, BuildFeature("BaseA", (1, 1)), CancellationToken.None);
        var baseB = await store.CreateAsync(PointsLayerId, BuildFeature("BaseB", (2, 2)), CancellationToken.None);
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"Diff{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildFeature("Inserted", (3, 3))],
            updates: [BuildFeature("UpdatedA", (1.5, 1.5), baseA.Id)],
            deletes: [baseB.Id],
            versionContext: ctx), CancellationToken.None);
        await store.ApplyEditsAsync(SecondaryLayerId, FeatureEditBatch.Create(
            creates: [BuildFeature("SecondaryInsert", (4, 4))],
            versionContext: ctx), CancellationToken.None);
        return (version, baseA, baseB);
    }

    private static async Task<List<VersionDifferenceFeature>> AssertDifferencesPaginationAsync(
        PostgresVersionManager manager,
        Guid versionId)
    {
        var all = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = versionId,
            Limit = 2,
            Offset = 0,
        }, CancellationToken.None);
        all.TotalCount.Should().Be(4);
        all.Differences.Should().HaveCount(2);
        all.ExceededTransferLimit.Should().BeTrue();

        var pageTwo = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = versionId,
            Limit = 2,
            Offset = 2,
        }, CancellationToken.None);
        pageTwo.Differences.Should().HaveCount(2);
        pageTwo.ExceededTransferLimit.Should().BeFalse();
        return [.. all.Differences, .. pageTwo.Differences];
    }

    private static async Task AssertUpdatesAndDeletesFilterAsync(
        PostgresVersionManager manager,
        Guid versionId,
        (long BaseAId, long BaseBId) ids)
    {
        var updatesAndDeletes = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = versionId,
            LayerIds = [PointsLayerId],
            DifferenceTypes = VersionDifferenceTypes.Updates | VersionDifferenceTypes.Deletes,
        }, CancellationToken.None);
        updatesAndDeletes.TotalCount.Should().Be(2);
        updatesAndDeletes.Differences.Should().Contain(d => d.ObjectId == ids.BaseAId
            && d.DifferenceType == VersionDifferenceType.Update
            && d.AttributesJson != null && d.AttributesJson.Contains("UpdatedA")
            && d.BaseAttributesJson != null && d.BaseAttributesJson.Contains("BaseA"));
        updatesAndDeletes.Differences.Should().Contain(d => d.ObjectId == ids.BaseBId
            && d.DifferenceType == VersionDifferenceType.Delete
            && d.BaseAttributesJson != null && d.BaseAttributesJson.Contains("BaseB"));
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
        var toUpdate = await store.CreateAsync(PointsLayerId, BuildFeature("OrigUpd", (1, 1)), CancellationToken.None);
        var toDelete = await store.CreateAsync(PointsLayerId, BuildFeature("OrigDel", (2, 2)), CancellationToken.None);
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"Restore{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);
        var ctx = VersionContext.ForVersion(version);

        var edit = await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildFeature("BranchOnly", (3, 3))],
            updates: [BuildFeature("BranchUpd", (1.5, 1.5), toUpdate.Id)],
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
        var deletedBoth = await store.CreateAsync(PointsLayerId, BuildFeature("BaseDeleted", (5, 5)), CancellationToken.None);
        var diverged = await store.CreateAsync(PointsLayerId, BuildFeature("BaseDiverged", (6, 6)), CancellationToken.None);
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"RestoreBase{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            updates: [BuildFeature("BranchDiverged", (6.5, 6.5), diverged.Id)],
            deletes: [deletedBoth.Id],
            versionContext: ctx), CancellationToken.None);

        await store.DeleteAsync(PointsLayerId, deletedBoth.Id, CancellationToken.None);
        await store.UpdateAsync(PointsLayerId, BuildFeature("DefaultDiverged", (6.9, 6.9), diverged.Id), CancellationToken.None);

        var (beforeGen, beforeMaxChangeGen) = await CaptureRestoreBaselineAsync(manager, version.VersionId);
        var result = await manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows = [new VersionRowTarget(PointsLayerId, deletedBoth.Id), new VersionRowTarget(PointsLayerId, diverged.Id)],
        }, CancellationToken.None);

        result.RestoredCount.Should().Be(2);
        await VerifyRestoreAdvancedChangesAsync(manager, (version.VersionId, beforeGen, beforeMaxChangeGen), (deletedBoth.Id, diverged.Id));

        var branchRows = await store.QueryAsync(PointsLayerId, new FeatureQuery { VersionContext = ctx }, CancellationToken.None);
        branchRows.Items.Select(NameOf).Should().BeEquivalentTo(["BaseDeleted", "BaseDiverged"]);

        await FluentActions.Awaiting(() => manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows = [new VersionRowTarget(PointsLayerId, diverged.Id)],
            Moment = version.CommonAncestorGeneration + 12345,
        })).Should().ThrowAsync<NotSupportedException>();
    }

    private async Task<(long BranchGen, long MaxChangeGen)> CaptureRestoreBaselineAsync(PostgresVersionManager manager, Guid versionId)
    {
        var lookup = new VersionIdentityLookup(versionId.ToString(), "alice", VersionVisibilityScope.IncludePrivate);
        var beforeRestore = await manager.ResolveVisibleAsync(lookup, CancellationToken.None);
        beforeRestore.Should().NotBeNull();
        return (beforeRestore!.Value.BranchGeneration, await ReadMaxChangeGenerationAsync(versionId));
    }

    private async Task VerifyRestoreAdvancedChangesAsync(
        PostgresVersionManager manager,
        (Guid VersionId, long BranchGen, long MaxChangeGen) baseline,
        (long DeletedId, long DivergedId) objectIds)
    {
        var lookup = new VersionIdentityLookup(baseline.VersionId.ToString(), "alice", VersionVisibilityScope.IncludePrivate);
        var afterVersion = await manager.ResolveVisibleAsync(lookup, CancellationToken.None);
        afterVersion.Should().NotBeNull();
        afterVersion!.Value.BranchGeneration.Should().BeGreaterThan(baseline.BranchGen);
        afterVersion.Value.BranchGeneration.Should().BeGreaterThan(baseline.MaxChangeGen);

        var recorded = await ReadChangeOperationsAfterAsync(baseline.VersionId, baseline.MaxChangeGen);
        // trigger_track_version_edits records one feature_changes row per UPDATE on honua.version_edits:
        // deletedBoth rewritten as op 1 (insert), diverged rewritten as op 2 (update).
        recorded.Should().BeEquivalentTo(new (long, short)[] { (objectIds.DeletedId, 1), (objectIds.DivergedId, 2) });
    }

    private async Task<long> ReadMaxChangeGenerationAsync(Guid versionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var maxCmd = new NpgsqlCommand(
            "SELECT COALESCE(MAX(generation), 0) FROM honua.feature_changes WHERE version_id = @version", conn);
        maxCmd.Parameters.AddWithValue("version", versionId);
        return (long)(await maxCmd.ExecuteScalarAsync(CancellationToken.None))!;
    }

    private async Task<List<(long ObjectId, short Operation)>> ReadChangeOperationsAfterAsync(Guid versionId, long beforeGen)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT objectid, operation
            FROM honua.feature_changes
            WHERE version_id = @version AND generation > @beforeGen
            ORDER BY generation
            """, conn);
        cmd.Parameters.AddWithValue("version", versionId);
        cmd.Parameters.AddWithValue("beforeGen", beforeGen);
        var recorded = new List<(long ObjectId, short Operation)>();
        await using var reader = await cmd.ExecuteReaderAsync(CancellationToken.None);
        while (await reader.ReadAsync(CancellationToken.None))
        {
            recorded.Add((reader.GetInt64(0), reader.GetInt16(1)));
        }

        return recorded;
    }

    [UnitTest]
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

    private static Feature BuildFeature(string name, (double X, double Y) coords, long id = 0)
    {
        var point = _geometryFactory.CreatePoint(new Coordinate(coords.X, coords.Y));
        point.SRID = 4326;
        return new Feature
        {
            Id = id,
            Geometry = _wkbWriter.Write(point),
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", name),
        };
    }

    private PostgresFeatureStoreRefactored CreateFeatureStore()
        => BranchVersioningAsyncReconcileTests.CreateTestFeatureStore(_fixture.DataSource, _schema);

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
