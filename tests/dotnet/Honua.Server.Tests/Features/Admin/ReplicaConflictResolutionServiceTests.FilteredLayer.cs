// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ReplicaConflictResolutionServiceTests
{
    [UnitTest]
    public async Task ResolveAsync_WhenRowLeftLayerFilter_KeepServerClosesWithoutWriteOrLeakingValues()
    {
        var repository = new FakeConflictRepository(Conflict(clientEditApplied: true));
        var tracker = new FakeChangeTracker();
        tracker.ChangesSinceBase.Add(Change(generation: 55));
        var applier = new RecordingApplier
        {
            Snapshot = new ReplicaConflictRowSnapshot(Exists: false, StateToken: null, StateJson: null)
            {
                HiddenByLayerFilter = true,
            }
        };
        var service = CreateService(repository, applier, tracker);

        var result = await service.ResolveAsync(Request(ReplicaConflictResolutionAction.KeepServer));

        result.Status.Should().Be(ReplicaConflictResolutionStatus.Applied);
        result.CommittedNewServerState.Should().BeFalse();
        result.Effect.Should().Be(ReplicaConflictResolutionEffect.None);
        result.Message.Should().BeNull();
        applier.Calls.Should().Be(0);
        repository.Current.Status.Should().Be(ReplicaConflictStatus.Resolved);
    }

    [UnitTest]
    public async Task ResolveAsync_WhenRowLeftLayerFilter_KeepServerNoEffectClosesAfterPostConflictEdit()
    {
        var repository = new FakeConflictRepository(Conflict(clientEditApplied: false));
        var tracker = new FakeChangeTracker();
        tracker.ChangesSinceBase.Add(Change(generation: 55));
        var applier = new RecordingApplier
        {
            Snapshot = new ReplicaConflictRowSnapshot(Exists: false, StateToken: null, StateJson: null)
            {
                HiddenByLayerFilter = true,
            }
        };
        var service = CreateService(repository, applier, tracker);

        var result = await service.ResolveAsync(Request(ReplicaConflictResolutionAction.KeepServer));

        result.Status.Should().Be(ReplicaConflictResolutionStatus.Applied);
        result.CommittedNewServerState.Should().BeFalse();
        result.Effect.Should().Be(ReplicaConflictResolutionEffect.None);
        applier.Calls.Should().Be(0);
        repository.Current.Status.Should().Be(ReplicaConflictStatus.Resolved);
    }

    [UnitTest]
    public async Task ResolveAsync_WhenRowLeftLayerFilter_AcceptClientIsRefusedWithExplanation()
    {
        var repository = new FakeConflictRepository(Conflict(clientEditApplied: false));
        var applier = new RecordingApplier
        {
            Snapshot = new ReplicaConflictRowSnapshot(Exists: false, StateToken: null, StateJson: null)
            {
                HiddenByLayerFilter = true,
            }
        };
        var service = CreateService(repository, applier, new FakeChangeTracker());

        var result = await service.ResolveAsync(Request(ReplicaConflictResolutionAction.AcceptClient));

        result.Status.Should().Be(ReplicaConflictResolutionStatus.NotApplicable);
        result.Message.Should().Contain("filter");
        applier.Calls.Should().Be(0);
        repository.Current.Status.Should().Be(ReplicaConflictStatus.Pending);
    }
}
