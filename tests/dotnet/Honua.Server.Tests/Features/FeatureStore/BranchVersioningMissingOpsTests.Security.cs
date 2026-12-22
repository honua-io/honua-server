// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Geometries;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.FeatureStore;

public sealed partial class BranchVersioningMissingOpsTests
{
    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task GetDifferencesAsync_EnforcesRowLevelReadPolicy_AndProtectsBothImages()
    {
        var store = CreateFeatureStore();
        var manager = CreateRegionScopedVersionManager("north");
        var (version, movedOutId, movedInId, hiddenDeleteId) = await SeedRlsDifferenceScenarioAsync(store, manager);

        var diffs = await manager.GetDifferencesAsync(new VersionDifferencesRequest
        {
            VersionId = version.VersionId,
            LayerIds = [PointsLayerId],
            Limit = 10,
        }, CancellationToken.None);

        diffs.TotalCount.Should().Be(4);
        diffs.Differences.Should().NotContain(d => d.ObjectId == hiddenDeleteId);
        diffs.Differences.Should().NotContain(d => d.AttributesJson != null && d.AttributesJson.Contains("south-insert"));

        var movedOut = diffs.Differences.Single(d => d.ObjectId == movedOutId);
        movedOut.AttributesJson.Should().BeNull();
        movedOut.GeometryWkt.Should().BeNull();
        movedOut.BaseAttributesJson.Should().Contain("north");

        var movedIn = diffs.Differences.Single(d => d.ObjectId == movedInId);
        movedIn.BaseAttributesJson.Should().BeNull();
        movedIn.BaseGeometryWkt.Should().BeNull();
        movedIn.AttributesJson.Should().Contain("north");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task GetDifferencesAsync_LayerFirstEditedDuringTheRead_IsNotReturned()
    {
        var store = CreateFeatureStore();
        var version = await CreateVersionManager().CreateAsync(
            new CreateVersionRequest($"LateLayer{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        var ctx = VersionContext.ForVersion(version);
        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildRegionFeature(("early", "north"), (1, 1))], versionContext: ctx));
        var manager = CreateRegionScopedVersionManager("north", whileResolving: () => store.ApplyEditsAsync(
            SecondaryLayerId,
            FeatureEditBatch.Create(creates: [BuildRegionFeature(("late", "south"), (2, 2))], versionContext: ctx)));

        var diffs = await manager.GetDifferencesAsync(
            new VersionDifferencesRequest { VersionId = version.VersionId, Limit = 10 }, CancellationToken.None);

        (await CountOverlayRowsAsync(version.VersionId)).Should().Be(2);
        diffs.TotalCount.Should().Be(1);
        diffs.Differences.Should().ContainSingle().Which.LayerId.Should().Be(PointsLayerId);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task RestoreRowsAsync_EnforcesRowLevelWritePolicy_AndRollsBackOnViolation()
    {
        var store = CreateFeatureStore();
        var manager = CreateRegionScopedVersionManager("north");
        var (version, northId, southId, movedInId) = await SeedRlsRestoreScenarioAsync(store, manager);

        var actSouth = () => manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows = [new VersionRowTarget(PointsLayerId, northId), new VersionRowTarget(PointsLayerId, southId)],
            CallerOwner = "alice",
        });
        await actSouth.Should().ThrowAsync<ResourceAccessDeniedException>();

        var actMovedIn = () => manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows = [new VersionRowTarget(PointsLayerId, movedInId)],
            CallerOwner = "alice",
        });
        await actMovedIn.Should().ThrowAsync<ResourceAccessDeniedException>();

        var overlayCount = await CountOverlayRowsAsync(version.VersionId);
        overlayCount.Should().Be(3);

        var ok = await manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows = [new VersionRowTarget(PointsLayerId, northId)],
            CallerOwner = "alice",
        });
        ok.RestoredCount.Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task ApplyEditsAsync_EnforcesDurableEditSessionOwnership()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"SessionWrite{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        var ctx = VersionContext.ForVersion(version);
        var session = await manager.StartSessionAsync(new VersionSessionRequest
        {
            VersionId = version.VersionId,
            Mode = VersionSessionMode.Edit,
            Owner = "alice",
        });

        await FluentActions.Awaiting(() => store.ApplyEditsAsync(PointsLayerId, VersionedCreate(ctx, ("bob-blocked", "bob"))))
            .Should().ThrowAsync<VersionLockedException>();
        await FluentActions.Awaiting(() => store.ApplyEditsAsync(PointsLayerId, VersionedCreate(ctx, ("anon-blocked", null))))
            .Should().ThrowAsync<VersionLockedException>();
        (await CountOverlayRowsAsync(version.VersionId)).Should().Be(0);

        (await store.ApplyEditsAsync(PointsLayerId, VersionedCreate(ctx, ("alice-ok", "alice")))).CreatedCount.Should().Be(1);
        (await manager.StopSessionAsync(new VersionStopSessionRequest
        {
            VersionId = version.VersionId,
            Mode = VersionSessionMode.Edit,
            Owner = "alice",
            SessionId = session.SessionId,
        })).Should().BeTrue();
        (await store.ApplyEditsAsync(PointsLayerId, VersionedCreate(ctx, ("bob-ok", "bob")))).CreatedCount.Should().Be(1);
    }

    private static FeatureEditBatch VersionedCreate(VersionContext ctx, (string Name, string? Owner) item)
        => FeatureEditBatch.Create(
            creates: [BuildRegionFeature((item.Name, "north"), (1, 1))],
            versionContext: ctx) with
        {
            CallerOwner = item.Owner,
        };

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task RestoreRowsAsync_HardDeletePaths_RecordInverseChangeAndAdvanceGeneration()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var toUpdate = await store.CreateAsync(PointsLayerId, BuildFeature("OrigUpd", (1, 1)));
        var toDelete = await store.CreateAsync(PointsLayerId, BuildFeature("OrigDel", (2, 2)));
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"GenAdvance{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        var ctx = VersionContext.ForVersion(version);

        var edit = await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildFeature("BranchIns", (3, 3))],
            updates: [BuildFeature("BranchUpd", (1.5, 1.5), toUpdate.Id)],
            deletes: [toDelete.Id],
            versionContext: ctx));
        var genBefore = await ReadMaxFeatureChangeGenerationAsync(version.VersionId);

        var restored = await manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows =
            [
                new VersionRowTarget(PointsLayerId, edit.CreatedIds[0]),
                new VersionRowTarget(PointsLayerId, toUpdate.Id),
                new VersionRowTarget(PointsLayerId, toDelete.Id),
            ],
            CallerOwner = "alice",
        });

        restored.RestoredCount.Should().Be(3);
        restored.BranchGeneration.Should().BeGreaterThan(genBefore);
        (await ReadBranchGenerationAsync(version.VersionId)).Should().Be(restored.BranchGeneration);

        var opsAfter = await ReadFeatureChangeOpsAfterAsync(version.VersionId, genBefore);
        opsAfter.Should().BeEquivalentTo([(edit.CreatedIds[0], (short)3), (toUpdate.Id, (short)2), (toDelete.Id, (short)1)]);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task RestoreRowsAsync_DeletedInBranchUpdatedInDefault_RewritesAsUpdateAndPosts()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var branchTarget = await store.CreateAsync(PointsLayerId, BuildFeature("BaseDiverged", (7, 7)));
        var v2 = await manager.CreateAsync(
            new CreateVersionRequest($"DivergedDel2{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        var ctx2 = VersionContext.ForVersion(v2);

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            deletes: [branchTarget.Id],
            versionContext: ctx2));
        await store.UpdateAsync(PointsLayerId, BuildFeature("DefaultEdited", (7.9, 7.9), branchTarget.Id));

        var restored = await manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = v2.VersionId,
            Rows = [new VersionRowTarget(PointsLayerId, branchTarget.Id)],
            CallerOwner = "alice",
        });

        restored.RestoredCount.Should().Be(1);
        restored.Outcomes.Single().Reason.Should().Be("restored_update");
        (await ReadOverlayOperationAsync(v2.VersionId, branchTarget.Id)).Should().Be(2);

        var reconcile = await manager.ReconcileAsync(v2.VersionId, VersionReconcilePolicy.VersionWins, VersionConflictDetection.ByAttribute);
        reconcile.CanPost.Should().BeTrue();
        var post = await manager.PostAsync(v2.VersionId);
        post.Posted.Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task RestoreRowsAsync_WithPublicObjectIdField_RestoresInsertUpdateAndDelete()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var upd = await store.CreateAsync(PointsLayerId, BuildFeatureWithPublicId(("OrigU", 5001), (1, 1)));
        var del = await store.CreateAsync(PointsLayerId, BuildFeatureWithPublicId(("OrigD", 5002), (2, 2)));
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"PublicOid{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildFeatureWithPublicId(("NewI", 5003), (3, 3))],
            updates: [BuildFeatureWithPublicId(("ModU", 5001), (1.5, 1.5), upd.Id)],
            deletes: [del.Id],
            versionContext: ctx));

        var result = await manager.RestoreRowsAsync(new VersionRestoreRowsRequest
        {
            VersionId = version.VersionId,
            Rows =
            [
                new VersionRowTarget(PointsLayerId, 5001),
                new VersionRowTarget(PointsLayerId, 5002),
                new VersionRowTarget(PointsLayerId, 5003),
            ],
            CallerOwner = "alice",
            PublicObjectIdFieldsByLayer = new Dictionary<int, string> { [PointsLayerId] = "parcel_id" },
        });

        result.RestoredCount.Should().Be(3);
        result.Outcomes.Select(o => o.ObjectId).Should().BeEquivalentTo([5001L, 5002L, 5003L]);
        var remaining = await store.QueryAsync(PointsLayerId, new FeatureQuery { VersionContext = ctx });
        remaining.Items.Select(NameOf).Should().BeEquivalentTo(["OrigU", "OrigD"]);
    }

    private async Task<(GdbVersion Version, long MovedOutId, long MovedInId, long HiddenDeleteId)>
        SeedRlsDifferenceScenarioAsync(PostgresFeatureStoreRefactored store, PostgresVersionManager manager)
    {
        var movedOut = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("orig-n", "north"), (1, 1)));
        var movedIn = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("orig-s", "south"), (2, 2)));
        var visibleDel = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("del-n", "north"), (3, 3)));
        var hiddenDel = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("del-s", "south"), (4, 4)));
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"RlsDiff{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        var ctx = VersionContext.ForVersion(version);

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildRegionFeature(("north-insert", "north"), (5, 5)), BuildRegionFeature(("south-insert", "south"), (6, 6))],
            updates: [BuildRegionFeature(("now-s", "south"), (1, 1), movedOut.Id), BuildRegionFeature(("now-n", "north"), (2, 2), movedIn.Id)],
            deletes: [visibleDel.Id, hiddenDel.Id],
            versionContext: ctx));
        return (version, movedOut.Id, movedIn.Id, hiddenDel.Id);
    }

    private async Task<(GdbVersion Version, long NorthId, long SouthId, long MovedInId)>
        SeedRlsRestoreScenarioAsync(PostgresFeatureStoreRefactored store, PostgresVersionManager manager)
    {
        var movedIn = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("orig-s", "south"), (1, 1)));
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"RlsRest{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        var ctx = VersionContext.ForVersion(version);

        var edit = await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildRegionFeature(("n-ins", "north"), (2, 2)), BuildRegionFeature(("s-ins", "south"), (3, 3))],
            updates: [BuildRegionFeature(("now-n", "north"), (1, 1), movedIn.Id)],
            versionContext: ctx));
        return (version, edit.CreatedIds[0], edit.CreatedIds[1], movedIn.Id);
    }

    private static async Task<SqlFragment?> BuildRegionFilterAsync(string allowedRegion, Func<Task>? whileResolving)
    {
        if (whileResolving is not null)
        {
            await whileResolving();
        }

        return new SqlFragment("attributes->>'region' = @p0", [allowedRegion]);
    }

    private PostgresVersionManager CreateRegionScopedVersionManager(string allowedRegion, Func<Task>? whileResolving = null)
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-points", Name = "points" },
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "binding-points", Name = "binding-points" },
            ResourceId = resource.Metadata.Id,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = $"{_schema}.features",
            StorageLayerId = PointsLayerId,
        };
        var graph = new TestMetadataV2GraphProvider(new MetadataV2Graph { Resources = [resource], StorageBindings = [binding] });
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        rls.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(_ => BuildRegionFilterAsync(allowedRegion, whileResolving));
        var resolver = new LayerReadSecurityResolver(graph, filterExpressionService: null, rls, fieldMaskSource: null);
        return new PostgresVersionManager(
            new Honua.Server.Tests.Infrastructure.TestDatabaseConnectionProvider(_fixture.DataSource, () => _schema),
            new PostgresVersionManagerOptions { SchemaName = _schema, ReadSecurity = resolver });
    }

    private static Feature BuildRegionFeature((string Name, string Region) attrs, (double X, double Y) coords, long id = 0)
    {
        var point = _geometryFactory.CreatePoint(new Coordinate(coords.X, coords.Y));
        point.SRID = 4326;
        return new Feature
        {
            Id = id,
            Geometry = _wkbWriter.Write(point),
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", attrs.Name).Add("region", attrs.Region),
        };
    }

    private static Feature BuildFeatureWithPublicId((string Name, long ParcelId) attrs, (double X, double Y) coords, long id = 0)
    {
        var point = _geometryFactory.CreatePoint(new Coordinate(coords.X, coords.Y));
        point.SRID = 4326;
        return new Feature
        {
            Id = id,
            Geometry = _wkbWriter.Write(point),
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", attrs.Name).Add("parcel_id", attrs.ParcelId),
        };
    }

    private async Task<long> CountOverlayRowsAsync(Guid versionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM honua.version_edits WHERE version_id = @vid", conn);
        cmd.Parameters.AddWithValue("vid", versionId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<long> ReadMaxFeatureChangeGenerationAsync(Guid versionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT COALESCE(MAX(generation), 0)::BIGINT FROM honua.feature_changes WHERE version_id = @vid", conn);
        cmd.Parameters.AddWithValue("vid", versionId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<long> ReadBranchGenerationAsync(Guid versionId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT branch_gen FROM honua.gdb_versions WHERE version_id = @vid", conn);
        cmd.Parameters.AddWithValue("vid", versionId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<short> ReadOverlayOperationAsync(Guid versionId, long objectId)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT operation FROM honua.version_edits WHERE version_id = @vid AND layer_id = @lid AND objectid = @oid", conn);
        cmd.Parameters.AddWithValue("vid", versionId);
        cmd.Parameters.AddWithValue("lid", PointsLayerId);
        cmd.Parameters.AddWithValue("oid", objectId);
        return (short)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<List<(long ObjectId, short Operation)>> ReadFeatureChangeOpsAfterAsync(Guid versionId, long genBefore)
    {
        await using var conn = await OpenSchemaConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT objectid, operation FROM honua.feature_changes WHERE version_id = @vid AND generation > @gen ORDER BY generation", conn);
        cmd.Parameters.AddWithValue("vid", versionId);
        cmd.Parameters.AddWithValue("gen", genBefore);
        var list = new List<(long, short)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add((reader.GetInt64(0), reader.GetInt16(1)));
        }

        return list;
    }
}
