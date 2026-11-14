// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class CachingReplicaStoreTests
{
    [Fact]
    public async Task GetAsync_WhenAnotherNodeUnregistersWarmedReplica_ReturnsNull()
    {
        var repository = new RecordingReplicaRepository();
        var firstNode = CreateStore(repository, CreateCache().Store);
        var secondNode = CreateStore(repository, CreateCache().Store);
        var replica = CreateReplicaState("replica-unregistered-on-another-node");
        await firstNode.SetAsync(replica);
        (await secondNode.GetAsync(replica.ReplicaId)).Should().NotBeNull();

        (await firstNode.RemoveAsync(replica.ReplicaId)).Should().BeTrue();

        (await secondNode.GetAsync(replica.ReplicaId)).Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_WhenAnotherNodeAdvancesWarmedReplica_ReturnsCurrentCursors()
    {
        var repository = new RecordingReplicaRepository();
        var firstNode = CreateStore(repository, CreateCache().Store);
        var secondNode = CreateStore(repository, CreateCache().Store);
        var replica = CreateReplicaState("replica-synced-on-another-node");
        await firstNode.SetAsync(replica);
        (await secondNode.GetAsync(replica.ReplicaId)).Should().NotBeNull();
        var updated = replica with { LastSyncGeneration = 5, UploadBaseGeneration = 5 };

        (await firstNode.TrySetSyncStateAsync(
            updated,
            replica.LastSyncGeneration,
            replica.UploadBaseGeneration)).Should().BeTrue();

        var actual = await secondNode.GetAsync(replica.ReplicaId);
        actual.Should().BeEquivalentTo(updated);
    }
}
