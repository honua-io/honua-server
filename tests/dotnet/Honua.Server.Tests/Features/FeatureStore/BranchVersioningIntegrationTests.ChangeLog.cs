// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.FeatureStore;

public sealed partial class BranchVersioningIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task GetChangesSinceAsync_UnpostedVersionDelete_StaysOutOfDefaultChangeLog()
    {
        var store = CreateFeatureStore();
        var tracker = CreateTracker();
        var before = await tracker.GetCommittedGenerationAsync();
        var feature = await store.CreateAsync(PointsLayerId, BuildFeature("draft-target", 31, 31), CancellationToken.None);
        var insertGeneration = await LatestDefaultGenerationAsync(feature.Id);
        var version = await CreateVersionManager().CreateAsync(
            new CreateVersionRequest("DraftDelete", "sde", VersionAccess.Public), CancellationToken.None);
        await store.ApplyEditsAsync(PointsLayerId,
            FeatureEditBatch.Create(deletes: [feature.Id], versionContext: VersionContext.ForVersion(version)),
            CancellationToken.None);
        var onlyFeature = new HashSet<long> { feature.Id };

        var fromStart = await tracker.GetChangesSinceAsync(before, [PointsLayerId], onlyFeature, CancellationToken.None);
        var afterInsert = await tracker.GetChangesSinceAsync(insertGeneration, [PointsLayerId], onlyFeature, CancellationToken.None);

        fromStart.Should().ContainSingle().Which.Operation.Should().Be(FeatureChangeOperation.Insert);
        afterInsert.Should().BeEmpty();
        (await tracker.HasLayerChangedSinceAsync(insertGeneration, PointsLayerId)).Should().BeFalse();

        (await CreateVersionManager().PostAsync(version.VersionId, CancellationToken.None)).Posted.Should().BeTrue();
        var afterPost = await tracker.GetChangesSinceAsync(insertGeneration, [PointsLayerId], onlyFeature, CancellationToken.None);
        afterPost.Should().ContainSingle().Which.Operation.Should().Be(FeatureChangeOperation.Delete);
    }
}
