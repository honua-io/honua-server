// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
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
}
