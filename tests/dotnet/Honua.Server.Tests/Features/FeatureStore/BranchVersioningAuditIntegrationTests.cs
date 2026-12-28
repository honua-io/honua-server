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
[Operation(Operations.VersionManagement)]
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
        post.PostedLayerIds.Should().Contain(PointsLayerId);

        var rows = await store.QueryAsync(PointsLayerId, new FeatureQuery { ObjectIds = [original.Id] }, CancellationToken.None);
        rows.Items.Should().ContainSingle();
        NameOf(rows.Items[0]).Should().Be("Branch");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task Reconcile_UpdateDelete_ResolveTakeVersion_SecondReconcileIsCleanAndPosts()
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

        var firstReconcile = await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        firstReconcile.Conflicts.Should().ContainSingle(c => c.ConflictType == ReplicaConflictType.UpdateDelete);

        var resolved = await manager.ResolveConflictsAsync(
            version.VersionId,
            [new VersionConflictResolution(PointsLayerId, original.Id, VersionConflictResolutionChoice.TakeVersion)],
            CancellationToken.None);
        resolved.Resolved.Should().Be(1);
        resolved.CanPost.Should().BeTrue();

        var secondReconcile = await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        secondReconcile.Conflicts.Should().BeEmpty();
        secondReconcile.CanPost.Should().BeTrue();

        var post = await manager.PostAsync(version.VersionId, CancellationToken.None);
        post.Posted.Should().BeTrue();
        post.AppliedChanges.Should().Be(1);
        post.PostedLayerIds.Should().Contain(PointsLayerId);

        var rows = await store.QueryAsync(PointsLayerId, new FeatureQuery { ObjectIds = [original.Id] }, CancellationToken.None);
        rows.Items.Should().ContainSingle();
        NameOf(rows.Items[0]).Should().Be("Branch");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task Reconcile_UpdateDeleteResolvedAlongsideOtherConflict_DoesNotReappearOnSecondReconcile()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var deletedRow = await store.CreateAsync(PointsLayerId, BuildFeature("BaseA", (1, 1)), CancellationToken.None);
        var editedRow = await store.CreateAsync(PointsLayerId, BuildFeature("BaseB", (3, 3)), CancellationToken.None);
        var version = await CreatePublicVersionAsync(manager);
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(
                updates: [BuildFeature("BranchA", (2, 2), deletedRow.Id), BuildFeature("BranchB", (4, 4), editedRow.Id)],
                versionContext: ctx),
            CancellationToken.None);
        await store.DeleteAsync(PointsLayerId, deletedRow.Id, CancellationToken.None);
        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(updates: [BuildFeature("DefaultB", (5, 5), editedRow.Id)]),
            CancellationToken.None);

        var first = await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        first.Conflicts.Should().HaveCount(2);

        await manager.ResolveConflictsAsync(
            version.VersionId,
            [new VersionConflictResolution(PointsLayerId, deletedRow.Id, VersionConflictResolutionChoice.TakeVersion)],
            CancellationToken.None);

        var second = await manager.ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        second.Conflicts.Should().ContainSingle().Which.ObjectId.Should().Be(editedRow.Id);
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
        var pending = await manager.GetPendingConflictsAsync(versionId, cancellationToken: CancellationToken.None);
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

        var pending = await manager.GetPendingConflictsAsync(version.VersionId, cancellationToken: CancellationToken.None);
        pending.Should().ContainSingle("conflict status must roll back when overlay update fails");
    }

    [IntegrationTest]
    public async Task ApplyEdits_DeletedVersion_FailsAndWritesNoOverlayRow()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var version = await CreatePublicVersionAsync(manager);
        var ctx = VersionContext.ForVersion(version);
        await manager.DeleteAsync(version.VersionId, CancellationToken.None);

        var result = await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(creates: [BuildFeature("ShouldFail", (1, 1))], versionContext: ctx),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.WasRolledBack.Should().BeTrue();
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM honua.version_edits WHERE version_id = $1", conn);
        cmd.Parameters.AddWithValue(version.VersionId);
        Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).Should().Be(0);
    }

    [IntegrationTest]
    public async Task ResolveConflicts_TakeBaseOnDuplicateInsert_IsRefusedAndConflictRemainsPending()
    {
        var manager = CreateVersionManager();
        var version = await CreatePublicVersionAsync(manager);
        const long sharedOid = 999001;
        await SeedDuplicateInsertConflictAsync(version.VersionId, sharedOid);

        var resolved = await manager.ResolveConflictsAsync(
            version.VersionId,
            [new VersionConflictResolution(PointsLayerId, sharedOid, VersionConflictResolutionChoice.TakeBase)],
            CancellationToken.None);

        resolved.Resolved.Should().Be(0);
        resolved.Remaining.Should().Be(1);
        resolved.CanPost.Should().BeFalse();
        var pending = await manager.GetPendingConflictsAsync(version.VersionId, cancellationToken: CancellationToken.None);
        pending.Should().ContainSingle();
    }

    private async Task SeedDuplicateInsertConflictAsync(Guid versionId, long sharedOid)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using (var cmd = new NpgsqlCommand($$"""
            INSERT INTO honua.version_edits (version_id, layer_id, objectid, operation, geometry, attributes, base_geometry, base_attributes)
            VALUES ($1, {{PointsLayerId}}, {{sharedOid}}, 1, ST_SetSRID(ST_MakePoint(1, 1), 4326), '{"name":"branch"}'::jsonb, NULL, NULL)
            """, conn))
        {
            cmd.Parameters.AddWithValue(versionId);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = new NpgsqlCommand($$"""
            INSERT INTO "{{_schema}}".features (objectid, layer_id, geometry, attributes)
            VALUES ({{sharedOid}}, {{PointsLayerId}}, ST_SetSRID(ST_MakePoint(2, 2), 4326), '{"name":"default"}'::jsonb)
            """, conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        await using var conflictCmd = new NpgsqlCommand($$"""
            INSERT INTO honua.version_conflicts (version_id, layer_id, objectid, conflict_type, status, default_attributes, default_geometry_wkt)
            VALUES ($1, {{PointsLayerId}}, {{sharedOid}}, 0, 0, '{"name":"default"}'::jsonb, 'POINT(2 2)')
            """, conn);
        conflictCmd.Parameters.AddWithValue(versionId);
        await conflictCmd.ExecuteNonQueryAsync();
    }

    [IntegrationTest]
    public async Task VersionOverlayRlsSql_NormalizesUnspecifiedDateTimeAndNonUtcDateTimeOffset()
    {
        var manager = CreateVersionManager();
        var version = await CreatePublicVersionAsync(manager);
        const long objectId = 999002;
        var unspecifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var nonUtcOffset = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.FromHours(2));

        await using var conn = await OpenSchemaConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var insertCmd = new NpgsqlCommand($$"""
            INSERT INTO honua.version_edits (version_id, layer_id, objectid, operation, geometry, attributes)
            VALUES ($1, {{PointsLayerId}}, {{objectId}}, 1, ST_SetSRID(ST_MakePoint(1, 1), 4326), '{"name":"tz"}'::jsonb)
            """, conn, tx))
        {
            insertCmd.Parameters.AddWithValue(version.VersionId);
            await insertCmd.ExecuteNonQueryAsync();
        }

        var predicate = new VersionOverlayRlsSql.OverlayRlsPredicate(
            new Honua.Core.Queries.Filters.SqlFragment("((@p0)::timestamptz = (@p1)::timestamptz)", [unspecifiedUtc, nonUtcOffset]),
            OverlayImageKind.Current);
        var matches = await VersionOverlayRlsSql.MatchesImageAsync(
            new VersionOverlayRlsSql.OverlayRlsCheck
            {
                Connection = conn,
                Transaction = tx,
                VersionId = version.VersionId,
                LayerId = PointsLayerId,
                ObjectId = objectId
            },
            predicate,
            CancellationToken.None);

        matches.Should().BeTrue();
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
