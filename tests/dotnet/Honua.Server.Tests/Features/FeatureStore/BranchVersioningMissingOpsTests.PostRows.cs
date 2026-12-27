// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.FeatureStore;

public sealed partial class BranchVersioningMissingOpsTests
{
    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task PostRowsAsync_DefaultChangedUnderARemainingRow_StillReportsThatConflict()
    {
        var store = CreateFeatureStore();
        var manager = CreateVersionManager();
        var posted = await store.CreateAsync(PointsLayerId, BuildFeature("BasePosted", (1, 1)), CancellationToken.None);
        var kept = await store.CreateAsync(PointsLayerId, BuildFeature("BaseKept", (2, 2)), CancellationToken.None);
        var version = await manager.CreateAsync(
            new CreateVersionRequest($"PostRows{Guid.NewGuid():N}", "alice", VersionAccess.Public), CancellationToken.None);
        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            updates: [BuildFeature("BranchPosted", (1, 1), posted.Id), BuildFeature("BranchKept", (2, 2), kept.Id)],
            versionContext: VersionContext.ForVersion(version)), CancellationToken.None);
        await store.UpdateAsync(PointsLayerId, BuildFeature("DefaultKept", (2, 2), kept.Id), CancellationToken.None);

        var result = await manager.PostRowsAsync(new VersionPostRowsRequest
        {
            VersionId = version.VersionId,
            Rows = [new VersionRowTarget(PointsLayerId, posted.Id)],
        }, CancellationToken.None);

        result.Posted.Should().BeTrue("the named row did not change on DEFAULT");
        result.AppliedChanges.Should().Be(1);
        var defaultRows = await store.QueryAsync(PointsLayerId, new FeatureQuery(), CancellationToken.None);
        defaultRows.Items.Select(NameOf).Should().BeEquivalentTo(["BranchPosted", "DefaultKept"]);
        var reconciled = await manager.ReconcileAsync(version.VersionId);
        reconciled.Conflicts.Should().ContainSingle().Which.ObjectId.Should().Be(kept.Id);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task PostAsync_BranchContainsRowOutsideRlsScope_ThrowsForbiddenAndLeavesDefaultUnchanged()
    {
        var store = CreateFeatureStore();
        var northManager = CreateRegionScopedVersionManager("north");
        var northRow = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("north-base", "north"), (1, 1)));
        var southRow = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("south-base", "south"), (2, 2)));
        var version = await northManager.CreateAsync(
            new CreateVersionRequest($"FullPostRls{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            updates: [BuildRegionFeature(("north-branch", "north"), (1, 1), northRow.Id)],
            deletes: [southRow.Id],
            versionContext: VersionContext.ForVersion(version)));

        var act = () => northManager.PostAsync(version.VersionId);

        await act.Should().ThrowAsync<ResourceAccessDeniedException>();
        (await CountOverlayRowsAsync(version.VersionId)).Should().Be(2);
        var defaultRows = await store.QueryAsync(PointsLayerId, new FeatureQuery());
        defaultRows.Items.Select(NameOf).Should().BeEquivalentTo(["north-base", "south-base"]);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task PostAsync_BranchUpdatesOutOfScopeDefaultRowIntoScope_ThrowsForbidden()
    {
        var store = CreateFeatureStore();
        var northManager = CreateRegionScopedVersionManager("north");
        var southRow = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("south-base", "south"), (2, 2)));
        var version = await northManager.CreateAsync(
            new CreateVersionRequest($"FullPostBaseRls{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            updates: [BuildRegionFeature(("moved-in", "north"), (2, 2), southRow.Id)],
            versionContext: VersionContext.ForVersion(version)));

        var act = () => northManager.PostAsync(version.VersionId);

        await act.Should().ThrowAsync<ResourceAccessDeniedException>();
        var defaultRows = await store.QueryAsync(PointsLayerId, new FeatureQuery());
        defaultRows.Items.Select(NameOf).Should().Equal("south-base");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task PostAsync_BranchContainsOnlyRowsInsideRlsScope_PostsAndClearsOverlay()
    {
        var store = CreateFeatureStore();
        var northManager = CreateRegionScopedVersionManager("north");
        var northUpdate = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("north-upd", "north"), (1, 1)));
        var northDelete = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("north-del", "north"), (2, 2)));
        var southUntouched = await store.CreateAsync(PointsLayerId, BuildRegionFeature(("south-stay", "south"), (3, 3)));
        var version = await northManager.CreateAsync(
            new CreateVersionRequest($"FullPostAllowed{Guid.NewGuid():N}", "alice", VersionAccess.Public));
        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(
            creates: [BuildRegionFeature(("north-new", "north"), (4, 4))],
            updates: [BuildRegionFeature(("north-upd-v2", "north"), (1, 1), northUpdate.Id)],
            deletes: [northDelete.Id],
            versionContext: VersionContext.ForVersion(version)));

        var result = await northManager.PostAsync(version.VersionId);

        result.Posted.Should().BeTrue();
        result.AppliedChanges.Should().Be(3);
        (await CountOverlayRowsAsync(version.VersionId)).Should().Be(0);
        var defaultRows = await store.QueryAsync(PointsLayerId, new FeatureQuery());
        defaultRows.Items.Select(NameOf).Should().BeEquivalentTo(["north-upd-v2", "north-new", "south-stay"]);
        defaultRows.Items.Should().Contain(row => row.Id == southUntouched.Id);
    }
}
