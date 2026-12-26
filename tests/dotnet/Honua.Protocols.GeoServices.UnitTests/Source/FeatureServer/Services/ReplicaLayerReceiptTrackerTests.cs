// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ReplicaLayerReceiptTrackerTests
{
    [Fact]
    public async Task ExecuteAsync_SecondLayerCommitsZeroRows_PreservesUnrecordedDispatchFromFirstLayer()
    {
        var tracker = await CreateTrackerAsync(new ScriptedCompleteReservationStore(failCount: int.MaxValue));

        await tracker.ExecuteAsync(
            publicLayerId: 0,
            () => Task.FromResult(new ReplicaLayerApplyResult(0, AppliedAdds: 1, AppliedUpdates: 0, AppliedDeletes: 0, Failed: false, FailureMessage: null)),
            CancellationToken.None);
        tracker.HasUnrecordedDispatch.Should().BeTrue();

        await tracker.ExecuteAsync(
            publicLayerId: 1,
            () => Task.FromResult(new ReplicaLayerApplyResult(1, AppliedAdds: 0, AppliedUpdates: 0, AppliedDeletes: 0, Failed: false, FailureMessage: null)),
            CancellationToken.None);

        tracker.HasUnrecordedDispatch.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_SecondLayerThrowsBeforeDispatch_PreservesUnrecordedDispatchFromFirstLayer()
    {
        var tracker = await CreateTrackerAsync(new ScriptedCompleteReservationStore(failCount: int.MaxValue));

        await tracker.ExecuteAsync(
            publicLayerId: 0,
            () => Task.FromResult(new ReplicaLayerApplyResult(0, AppliedAdds: 1, AppliedUpdates: 0, AppliedDeletes: 0, Failed: false, FailureMessage: null)),
            CancellationToken.None);
        tracker.HasUnrecordedDispatch.Should().BeTrue();

        var act = () => tracker.ExecuteAsync(
            publicLayerId: 1,
            () => throw new InvalidOperationException("failed before dispatch"),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        tracker.HasUnrecordedDispatch.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_SecondLayerRecordsReceipt_PreservesUnrecordedDispatchFromFirstLayer()
    {
        var reservationStore = new ScriptedCompleteReservationStore(failCount: 1);
        var tracker = await CreateTrackerAsync(reservationStore);

        await tracker.ExecuteAsync(
            publicLayerId: 0,
            () => Task.FromResult(new ReplicaLayerApplyResult(0, AppliedAdds: 1, AppliedUpdates: 0, AppliedDeletes: 0, Failed: false, FailureMessage: null)),
            CancellationToken.None);
        tracker.HasUnrecordedDispatch.Should().BeTrue();

        await tracker.ExecuteAsync(
            publicLayerId: 1,
            () => Task.FromResult(new ReplicaLayerApplyResult(1, AppliedAdds: 1, AppliedUpdates: 0, AppliedDeletes: 0, Failed: false, FailureMessage: null)),
            CancellationToken.None);

        reservationStore.CompleteCalls.Should().Be(2);
        tracker.HasUnrecordedDispatch.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_AddsOnlyUnknownCommitOutcome_RecordsReceiptInsteadOfReleasing()
    {
        var reservationStore = new ScriptedCompleteReservationStore(failCount: 0);
        var tracker = await CreateTrackerAsync(reservationStore);
        var response = new ApplyEditsResponse
        {
            Success = false,
            AddResults =
            [
                new EditResult
                {
                    Success = false,
                    Error = new EditError { Code = GeoServicesEditErrorCodes.CommitOutcomeUnknown, Description = "unknown" }
                }
            ]
        };
        var indeterminate = FeatureServerReplicaEditApplier.CollectEditIndexes(
            response,
            new FeatureServerReplicaEditApplier.EditSlotSets([0], [], []),
            committed: false);
        indeterminate.Should().Equal(0);

        await tracker.ExecuteAsync(
            publicLayerId: 0,
            () => Task.FromResult(new ReplicaLayerApplyResult(
                0,
                AppliedAdds: 0,
                AppliedUpdates: 0,
                AppliedDeletes: 0,
                Failed: true,
                FailureMessage: "unknown",
                IndeterminateEditIndexes: indeterminate)),
            CancellationToken.None);

        reservationStore.CompleteCalls.Should().Be(1);
        tracker.HasUnrecordedDispatch.Should().BeFalse();
    }

    private static async Task<ReplicaLayerReceiptTracker> CreateTrackerAsync(IIdempotencyReservationStore reservationStore)
    {
        var store = new DistributedReplicaUploadIdempotencyStore(
            reservationStore,
            NullLogger<DistributedReplicaUploadIdempotencyStore>.Instance);
        var request = new ReplicaSyncRequest(
            ReplicaId: "replica-1",
            ServiceId: "svc",
            Direction: ReplicaSyncDirection.Upload,
            BaseGeneration: 1,
            LayerEdits: ImmutableArray.Create(
                new ReplicaUploadLayerEdits(0, 10, ImmutableArray<ReplicaUploadEdit>.Empty),
                new ReplicaUploadLayerEdits(1, 11, ImmutableArray<ReplicaUploadEdit>.Empty)));
        var scope = new ReplicaUploadLayerReceiptScope(
            new ReplicaUploadIdempotencyScope("svc", "replica-1", new IdempotencyCaller("none", "alice"), "key:u1"),
            UploadCursor: 1,
            request);
        var receipts = await ReplicaUploadLayerReceipts.LoadAsync(store, scope, CancellationToken.None);
        var applier = (FeatureServerReplicaEditApplier)RuntimeHelpers.GetUninitializedObject(typeof(FeatureServerReplicaEditApplier));
        typeof(FeatureServerReplicaEditApplier)
            .GetField("_addResults", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(applier, new List<ServiceLayerEditResult>());
        return new ReplicaLayerReceiptTracker(applier, receipts);
    }

    private sealed class ScriptedCompleteReservationStore(int failCount) : IIdempotencyReservationStore
    {
        private int _nextToken;
        private int _completeIndex;

        public int CompleteCalls => Volatile.Read(ref _completeIndex);

        public Task<byte[]?> FindReceiptAsync(string scopeKey, CancellationToken cancellationToken)
            => Task.FromResult<byte[]?>(null);

        public Task<IdempotencyReservation?> TryReserveAsync(string scopeKey, TimeSpan reservationWindow, CancellationToken cancellationToken)
            => Task.FromResult<IdempotencyReservation?>(
                new IdempotencyReservation(scopeKey, $"tok-{Interlocked.Increment(ref _nextToken)}"));

        public Task<bool> CompleteAsync(IdempotencyReceiptWrite write, TimeSpan receiptRetention, CancellationToken cancellationToken)
            => Task.FromResult(Interlocked.Increment(ref _completeIndex) > failCount);

        public Task<bool> ExtendAsync(
            IdempotencyReservation reservation, TimeSpan reservationWindow, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task ReleaseAsync(IdempotencyReservation reservation, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
