// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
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
public sealed partial class BranchVersioningAuditIntegrationTests : IClassFixture<PrivateDatabaseFixtureAdapter>, IAsyncLifetime
{
    private const int PointsLayerId = 91099;
    private static readonly GeometryFactory _geometryFactory = new(new PrecisionModel(), 4326);
    private static readonly WKBWriter _wkbWriter = new();

    private readonly PrivateDatabaseFixtureAdapter _fixture;
    private readonly string _schema;

    public BranchVersioningAuditIntegrationTests(PrivateDatabaseFixtureAdapter fixture)
    {
        _fixture = fixture;
        _schema = $"test_bvaudit_{Guid.NewGuid():N}";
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
            VALUES ({PointsLayerId}, 'BV Audit Points', '{_schema}', 'features', 'Point', 4326)
            ON CONFLICT (layer_id) DO UPDATE SET srid = EXCLUDED.srid;
            """);
        await _fixture.SeedIsolatedLayerCatalogAsync(_schema, (PointsLayerId, "BV Audit Points", "Point"));
    }

    public Task DisposeAsync() => _fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task CreateThenUpdateInSameBranch_Post_InsertsUpdatedFeatureIntoDefault()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var version = await CreatePublicVersionAsync(manager);
        var ctx = VersionContext.ForVersion(version);

        var created = await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(creates: [BuildFeature("Initial", (1, 1))], versionContext: ctx),
            CancellationToken.None);
        created.CreatedIds.Should().ContainSingle();
        var oid = created.CreatedIds[0];

        var updated = await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(updates: [BuildFeature("Updated", (2, 2), oid)], versionContext: ctx),
            CancellationToken.None);
        updated.UpdatedCount.Should().Be(1);

        var reconcile = await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        reconcile.CanPost.Should().BeTrue();

        var post = await manager.PostAsync(version.VersionId, CancellationToken.None);
        post.Posted.Should().BeTrue();
        post.AppliedChanges.Should().Be(1);

        var rows = await store.QueryAsync(PointsLayerId, new FeatureQuery { ObjectIds = [oid] }, CancellationToken.None);
        rows.Items.Should().ContainSingle();
        NameOf(rows.Items[0]).Should().Be("Updated");
    }

    [IntegrationTest]
    public async Task Reconcile_UpdateDelete_ResolveTakeVersion_PostRecreatesFeature()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var original = await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var version = await CreatePublicVersionAsync(manager);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(updates: [BuildFeature("Branch", (2, 2), original.Id)], versionContext: ctx),
            CancellationToken.None);
        await store.DeleteAsync(PointsLayerId, original.Id, CancellationToken.None);

        var reconcile = await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        reconcile.Conflicts.Should().ContainSingle(c => c.ConflictType == ReplicaConflictType.UpdateDelete);

        var resolved = await manager.ResolveConflictsAsync(
            version.VersionId,
            [new VersionConflictResolution(PointsLayerId, original.Id, VersionConflictResolutionChoice.TakeVersion)],
            CancellationToken.None);
        resolved.CanPost.Should().BeTrue();

        var post = await manager.PostAsync(version.VersionId, CancellationToken.None);
        post.Posted.Should().BeTrue();
        post.AppliedChanges.Should().Be(1);

        var rows = await store.QueryAsync(PointsLayerId, new FeatureQuery { ObjectIds = [original.Id] }, CancellationToken.None);
        rows.Items.Should().ContainSingle();
        NameOf(rows.Items[0]).Should().Be("Branch");
    }

    [IntegrationTest]
    public async Task Reconcile_UpdateDelete_VersionWins_PostRecreatesFeature()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var original = await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var version = await CreatePublicVersionAsync(manager);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(updates: [BuildFeature("BranchWins", (2, 2), original.Id)], versionContext: ctx),
            CancellationToken.None);
        await store.DeleteAsync(PointsLayerId, original.Id, CancellationToken.None);

        var reconcile = await manager.ReconcileAsync(
            version.VersionId, VersionReconcilePolicy.VersionWins, cancellationToken: CancellationToken.None);
        reconcile.CanPost.Should().BeTrue();

        var post = await manager.PostAsync(version.VersionId, CancellationToken.None);
        post.Posted.Should().BeTrue();
        post.AppliedChanges.Should().Be(1);

        var rows = await store.QueryAsync(PointsLayerId, new FeatureQuery { ObjectIds = [original.Id] }, CancellationToken.None);
        rows.Items.Should().ContainSingle();
        NameOf(rows.Items[0]).Should().Be("BranchWins");
    }

    [IntegrationTest]
    public async Task ResolveConflicts_TakeDefault_AfterDefaultDrifts_PostBlocksInsteadOfAcceptingUnseenEdit()
    {
        var (store, manager, versionId, oid) = await SetupConflictWithUnseenDefaultEditAsync();

        await manager.ResolveConflictsAsync(
            versionId,
            [new VersionConflictResolution(PointsLayerId, oid, VersionConflictResolutionChoice.TakeDefault)],
            CancellationToken.None);

        var post = await manager.PostAsync(versionId, CancellationToken.None);
        post.Posted.Should().BeFalse("DEFAULT changed after reconcile; TakeDefault must not silently accept unseen edit");
        post.BlockedByConflicts.Should().BeTrue();
        var pending = await manager.GetPendingConflictsAsync(versionId, CancellationToken.None);
        pending.Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task ResolveConflicts_TakeBase_AfterDefaultDrifts_PostBlocksInsteadOfOverwritingUnseenEdit()
    {
        var (store, manager, versionId, oid) = await SetupConflictWithUnseenDefaultEditAsync();

        await manager.ResolveConflictsAsync(
            versionId,
            [new VersionConflictResolution(PointsLayerId, oid, VersionConflictResolutionChoice.TakeBase)],
            CancellationToken.None);

        var post = await manager.PostAsync(versionId, CancellationToken.None);
        post.Posted.Should().BeFalse("DEFAULT changed after reconcile; TakeBase must not overwrite unseen edit");
        post.BlockedByConflicts.Should().BeTrue();

        var rows = await store.QueryAsync(PointsLayerId, new FeatureQuery { ObjectIds = [oid] }, CancellationToken.None);
        NameOf(rows.Items[0]).Should().Be("DefaultUnseen");
    }

    [IntegrationTest]
    public async Task ResolveConflicts_TakeDefault_WhenDefaultDriftsThenReturnsToBase_LeavesConflictPending()
    {
        var (store, manager, versionId, oid) = await SetupConflictWithUnseenDefaultEditAsync();
        await store.UpdateAsync(PointsLayerId, BuildFeature("Base", (1, 1), oid), CancellationToken.None);

        var resolved = await manager.ResolveConflictsAsync(
            versionId,
            [new VersionConflictResolution(PointsLayerId, oid, VersionConflictResolutionChoice.TakeDefault)],
            CancellationToken.None);
        resolved.Resolved.Should().Be(0);
        resolved.Remaining.Should().Be(1);
        resolved.CanPost.Should().BeFalse();

        var post = await manager.PostAsync(versionId, CancellationToken.None);
        post.Posted.Should().BeFalse();
        post.BlockedByConflicts.Should().BeTrue();
    }

    [IntegrationTest]
    public async Task Post_TwoPromotedInsertsForSameDeletedOid_SecondPostBlocksAsConflict()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var original = await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var first = await CreatePublicVersionAsync(manager);
        var second = await CreatePublicVersionAsync(manager);

        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(updates: [BuildFeature("First", (2, 2), original.Id)], versionContext: VersionContext.ForVersion(first)),
            CancellationToken.None);
        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(updates: [BuildFeature("Second", (3, 3), original.Id)], versionContext: VersionContext.ForVersion(second)),
            CancellationToken.None);
        await store.DeleteAsync(PointsLayerId, original.Id, CancellationToken.None);

        (await manager.ReconcileAsync(first.VersionId, VersionReconcilePolicy.VersionWins, cancellationToken: CancellationToken.None)).CanPost.Should().BeTrue();
        (await manager.ReconcileAsync(second.VersionId, VersionReconcilePolicy.VersionWins, cancellationToken: CancellationToken.None)).CanPost.Should().BeTrue();

        (await manager.PostAsync(first.VersionId, CancellationToken.None)).Posted.Should().BeTrue();
        var secondPost = await manager.PostAsync(second.VersionId, CancellationToken.None);
        secondPost.Posted.Should().BeFalse();
        secondPost.BlockedByConflicts.Should().BeTrue();
    }

    [IntegrationTest]
    public async Task ResolveConflicts_OverlayUpdateFails_RollsBackConflictStatusToPending()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var original = await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var version = await CreatePublicVersionAsync(manager);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(updates: [BuildFeature("Branch", (1, 1), original.Id)], versionContext: ctx),
            CancellationToken.None);
        await store.UpdateAsync(PointsLayerId, BuildFeature("Default", (1, 1), original.Id), CancellationToken.None);

        await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        var triggerName = $"trigger_fail_overlay_{version.VersionId:N}";
        await InstallFailingOverlayTriggerAsync(triggerName, version.VersionId);
        try
        {
            var act = () => manager.ResolveConflictsAsync(
                version.VersionId,
                [new VersionConflictResolution(PointsLayerId, original.Id, VersionConflictResolutionChoice.TakeDefault)],
                CancellationToken.None);
            await act.Should().ThrowAsync<PostgresException>();
        }
        finally
        {
            await DropFailingOverlayTriggerAsync(triggerName);
        }

        var pending = await manager.GetPendingConflictsAsync(version.VersionId, CancellationToken.None);
        pending.Should().ContainSingle("conflict status must roll back when overlay update fails");
    }

    [IntegrationTest]
    public async Task Reconcile_WhenLockLostMidOperation_DoesNotResetNewHoldersState()
    {
        var store = CreateFeatureStore();
        await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var (versionLock, lost) = CreateSimulatedLostLock();
        var manager = CreateVersionManager(versionLock);
        var version = await CreatePublicVersionAsync(manager);

        var openCount = 0;
        var provider = new InterceptingConnectionProvider(
            new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema),
            async () =>
            {
                // Call 1 = LoadVersionAsync, Call 2 = SetVersionStateAsync(Reconciling),
                // Call 3 = AdvancePrefixAsync (inside try -> finally!).
                if (Interlocked.Increment(ref openCount) == 3)
                {
                    await SetStateAsync(version.VersionId, VersionState.Posting);
                    await lost.CancelAsync();
                }
            });
        var racingManager = new PostgresVersionManager(provider, _schema, versionLock);

        var act = () => racingManager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        await act.Should().ThrowAsync<VersionLockedException>();

        var state = await ReadStateAsync(version.VersionId);
        state.Should().Be(VersionState.Posting, "an evicted lock holder must not overwrite the new holder's state");
    }

    [IntegrationTest]
    public async Task Reconcile_WhenLockLostWithoutSuccessor_RecoversVersionStateToActive()
    {
        var store = CreateFeatureStore();
        await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var (versionLock, lost) = CreateSimulatedLostLock();
        var manager = CreateVersionManager(versionLock);
        var version = await CreatePublicVersionAsync(manager);

        var openCount = 0;
        var provider = new InterceptingConnectionProvider(
            new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema),
            async () =>
            {
                if (Interlocked.Increment(ref openCount) == 3)
                {
                    await lost.CancelAsync();
                }
            });
        var racingManager = new PostgresVersionManager(provider, _schema, versionLock);

        var act = () => racingManager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        await act.Should().ThrowAsync<VersionLockedException>();

        var state = await ReadStateAsync(version.VersionId);
        state.Should().Be(VersionState.Active, "lease loss without a successor must recover the version state");
    }

    [IntegrationTest]
    public async Task ResolveVisibleAsync_BareNameShadowedByOlderPrivateVersion_ReturnsVisiblePublicVersion()
    {
        var manager = CreateVersionManager();
        var branchName = $"shadow_{Guid.NewGuid():N}";
        await manager.CreateAsync(new CreateVersionRequest(branchName, "alice", VersionAccess.Private), CancellationToken.None);
        var publicVersion = await manager.CreateAsync(new CreateVersionRequest(branchName, "bob", VersionAccess.Public), CancellationToken.None);

        var resolved = await manager.ResolveVisibleAsync(
            new VersionIdentityLookup(branchName, "charlie", IncludePrivate: false),
            CancellationToken.None);

        resolved.Should().NotBeNull();
        resolved!.Value.VersionId.Should().Be(publicVersion.VersionId);
    }

    private async Task<(PostgresFeatureStoreRefactored Store, PostgresVersionManager Manager, Guid VersionId, long Oid)>
        SetupConflictWithUnseenDefaultEditAsync()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var original = await store.CreateAsync(PointsLayerId, BuildFeature("Base", (1, 1)), CancellationToken.None);
        var version = await CreatePublicVersionAsync(manager);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(updates: [BuildFeature("Branch", (1, 1), original.Id)], versionContext: ctx),
            CancellationToken.None);
        await store.UpdateAsync(PointsLayerId, BuildFeature("DefaultSeen", (1, 1), original.Id), CancellationToken.None);

        var reconcile = await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        reconcile.Conflicts.Should().ContainSingle();

        await store.UpdateAsync(PointsLayerId, BuildFeature("DefaultUnseen", (1, 1), original.Id), CancellationToken.None);
        return (store, manager, version.VersionId, original.Id);
    }

    private async Task<GdbVersion> CreatePublicVersionAsync(PostgresVersionManager manager)
        => await manager.CreateAsync(
            new CreateVersionRequest($"Audit_{Guid.NewGuid():N}", "sde", VersionAccess.Public),
            CancellationToken.None);

    private async Task InstallFailingOverlayTriggerAsync(string triggerName, Guid versionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE OR REPLACE FUNCTION honua.{triggerName}_fn() RETURNS TRIGGER AS $$
            BEGIN
                IF NEW.version_id = '{versionId:D}'::uuid THEN
                    RAISE EXCEPTION 'simulated overlay failure';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER {triggerName}
                BEFORE UPDATE ON honua.version_edits
                FOR EACH ROW EXECUTE FUNCTION honua.{triggerName}_fn();
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task DropFailingOverlayTriggerAsync(string triggerName)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            DROP TRIGGER IF EXISTS {triggerName} ON honua.version_edits;
            DROP FUNCTION IF EXISTS honua.{triggerName}_fn();
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task SetStateAsync(Guid versionId, VersionState state)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE honua.gdb_versions SET state = @state WHERE version_id = @id", conn);
        cmd.Parameters.AddWithValue("state", (short)state);
        cmd.Parameters.AddWithValue("id", versionId);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<VersionState> ReadStateAsync(Guid versionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT state FROM honua.gdb_versions WHERE version_id = @id", conn);
        cmd.Parameters.AddWithValue("id", versionId);
        return (VersionState)(short)(await cmd.ExecuteScalarAsync())!;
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
    {
        var connectionProvider = new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema);
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new Microsoft.Extensions.ObjectPool.StringBuilderPooledObjectPolicy());
        var dictionaryPool = poolProvider.Create(new DictionaryPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var cacheManager = new FeatureCacheManager(connectionProvider, NullLogger<FeatureCacheManager>.Instance, _schema);
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor, _schema);
        var dataAccess = new FeatureDataAccess(new FeatureDataAccessDependencies(
            connectionProvider, geometryProcessor, cacheManager, dictionaryPool,
            StatementCache: null, Logger: NullLogger<FeatureDataAccess>.Instance,
            PerformanceOptions: null, LimitsOptions: null, PerformanceMonitor: null, SchemaName: _schema));
        return new PostgresFeatureStoreRefactored(
            queryBuilder, dataAccess, cacheManager, connectionProvider, dictionaryPool,
            connectionEncryptionService: null, filterExpressionService: null);
    }

    private PostgresVersionManager CreateVersionManager(IVersionLock? versionLock = null)
    {
        var connectionProvider = new TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema);
        return new PostgresVersionManager(connectionProvider, _schema, versionLock);
    }

    private async Task<NpgsqlConnection> OpenSchemaConnectionAsync()
    {
        var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SET search_path TO {_schema}, public;";
        await cmd.ExecuteNonQueryAsync();
        return connection;
    }
}
