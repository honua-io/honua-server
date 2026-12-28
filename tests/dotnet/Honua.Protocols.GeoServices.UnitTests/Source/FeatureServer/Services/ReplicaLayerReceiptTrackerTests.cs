// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer;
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

    [Fact]
    public async Task ExecuteAsync_CommittedLayer_PersistsEditResultsForRecordedLayerReplay()
    {
        var reservationStore = new ScriptedCompleteReservationStore(failCount: 0);
        var (tracker, applier) = await CreateTrackerAndApplierAsync(reservationStore);
        var layer0Edit = new ServiceLayerEditResult
        {
            Id = 0,
            UpdateResults = [new EditResult { ObjectId = 10, Success = true }]
        };
        GetLayerEditResults(applier).Add(layer0Edit);

        await tracker.ExecuteAsync(
            publicLayerId: 0,
            () => Task.FromResult(new ReplicaLayerApplyResult(0, AppliedAdds: 0, AppliedUpdates: 1, AppliedDeletes: 0, Failed: false, FailureMessage: null)),
            CancellationToken.None);

        reservationStore.SavedRecords.Should().ContainSingle()
            .Which.EditResults.Should().ContainSingle()
            .Which.UpdateResults.Should().ContainSingle()
            .Which.ObjectId.Should().Be(10);

        var layer1Edit = new ServiceLayerEditResult
        {
            Id = 1,
            UpdateResults = [new EditResult { ObjectId = 20, Success = false, Error = new EditError { Code = 404, Description = "missing" } }]
        };
        GetLayerEditResults(applier).Clear();
        GetLayerEditResults(applier).Add(layer1Edit);

        var combined = FeatureServerEndpoints.CombineEditResults(
            applier,
            new Dictionary<int, ReplicaUploadRecord> { [0] = reservationStore.SavedRecords[0] });
        combined.Select(static layer => layer.Id).Should().Equal(0, 1);
        combined[0].UpdateResults![0].ObjectId.Should().Be(10);
        combined[1].UpdateResults![0].ObjectId.Should().Be(20);
    }

    [Fact]
    public async Task LoadAsync_DifferentExplicitUploadKeysWithSameEdits_DoNotShareLayerReceipt()
    {
        var reservationStore = new KeyedReservationStore();
        var store = new DistributedReplicaUploadIdempotencyStore(
            reservationStore,
            NullLogger<DistributedReplicaUploadIdempotencyStore>.Instance);
        var request = new ReplicaSyncRequest(
            ReplicaId: "replica-1",
            ServiceId: "svc",
            Direction: ReplicaSyncDirection.Upload,
            BaseGeneration: 1,
            LayerEdits: ImmutableArray.Create(
                new ReplicaUploadLayerEdits(0, 10, ImmutableArray<ReplicaUploadEdit>.Empty)));
        var firstScope = new ReplicaUploadLayerReceiptScope(
            new ReplicaUploadIdempotencyScope("svc", "replica-1", new IdempotencyCaller("none", "alice"), "key:req-1"),
            UploadCursor: 1,
            request);
        var firstReceipts = await ReplicaUploadLayerReceipts.LoadAsync(store, firstScope, CancellationToken.None);
        var token = (await firstReceipts.TryReserveAsync(0, CancellationToken.None))!;
        var applied = new ReplicaLayerApplyResult(0, AppliedAdds: 1, AppliedUpdates: 0, AppliedDeletes: 0, Failed: false, FailureMessage: null);
        (await firstReceipts.RecordAsync(0, token, new(applied, null))).Should().BeTrue();

        var sameKeyReceipts = await ReplicaUploadLayerReceipts.LoadAsync(store, firstScope, CancellationToken.None);
        sameKeyReceipts.Recorded.Should().ContainKey(0);

        var otherKeyScope = firstScope with { Upload = firstScope.Upload with { UploadKey = "key:req-2" } };
        var otherKeyReceipts = await ReplicaUploadLayerReceipts.LoadAsync(store, otherKeyScope, CancellationToken.None);
        otherKeyReceipts.Recorded.Should().BeEmpty("two different explicit requests must not share a layer receipt");
    }

    [Fact]
    public async Task LoadAsync_KeylessUploadsWithSameEditsAtSameCursor_ShareLayerReceipt()
    {
        var reservationStore = new KeyedReservationStore();
        var store = new DistributedReplicaUploadIdempotencyStore(
            reservationStore,
            NullLogger<DistributedReplicaUploadIdempotencyStore>.Instance);
        var request = new ReplicaSyncRequest(
            ReplicaId: "replica-1",
            ServiceId: "svc",
            Direction: ReplicaSyncDirection.Upload,
            BaseGeneration: 1,
            LayerEdits: ImmutableArray.Create(
                new ReplicaUploadLayerEdits(0, 10, ImmutableArray<ReplicaUploadEdit>.Empty)));
        var firstScope = new ReplicaUploadLayerReceiptScope(
            new ReplicaUploadIdempotencyScope("svc", "replica-1", new IdempotencyCaller("none", "alice"), "fingerprint:aaa:1"),
            UploadCursor: 1,
            request);
        var firstReceipts = await ReplicaUploadLayerReceipts.LoadAsync(store, firstScope, CancellationToken.None);
        var token = (await firstReceipts.TryReserveAsync(0, CancellationToken.None))!;
        var applied = new ReplicaLayerApplyResult(0, AppliedAdds: 1, AppliedUpdates: 0, AppliedDeletes: 0, Failed: false, FailureMessage: null);
        (await firstReceipts.RecordAsync(0, token, new(applied, null))).Should().BeTrue();

        var resendScope = firstScope with { Upload = firstScope.Upload with { UploadKey = "fingerprint:bbb:1" } };
        var resendReceipts = await ReplicaUploadLayerReceipts.LoadAsync(store, resendScope, CancellationToken.None);
        resendReceipts.Recorded.Should().ContainKey(0);
    }

    private static async Task<ReplicaLayerReceiptTracker> CreateTrackerAsync(IIdempotencyReservationStore reservationStore)
        => (await CreateTrackerAndApplierAsync(reservationStore)).Tracker;

    private static async Task<(ReplicaLayerReceiptTracker Tracker, FeatureServerReplicaEditApplier Applier)> CreateTrackerAndApplierAsync(
        IIdempotencyReservationStore reservationStore)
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
        typeof(FeatureServerReplicaEditApplier)
            .GetField("_layerEditResults", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(applier, new List<ServiceLayerEditResult>());
        return (new ReplicaLayerReceiptTracker(applier, receipts), applier);
    }

    private static List<ServiceLayerEditResult> GetLayerEditResults(FeatureServerReplicaEditApplier applier)
        => (List<ServiceLayerEditResult>)typeof(FeatureServerReplicaEditApplier)
            .GetField("_layerEditResults", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(applier)!;

    private sealed class ScriptedCompleteReservationStore(int failCount) : IIdempotencyReservationStore
    {
        private int _nextToken;
        private int _completeIndex;
        private readonly List<ReplicaUploadRecord> _savedRecords = [];

        public int CompleteCalls => Volatile.Read(ref _completeIndex);

        public List<ReplicaUploadRecord> SavedRecords => _savedRecords;

        public Task<byte[]?> FindReceiptAsync(string scopeKey, CancellationToken cancellationToken)
            => Task.FromResult<byte[]?>(null);

        public Task<IdempotencyReservation?> TryReserveAsync(string scopeKey, TimeSpan reservationWindow, CancellationToken cancellationToken)
            => Task.FromResult<IdempotencyReservation?>(
                new IdempotencyReservation(scopeKey, $"tok-{Interlocked.Increment(ref _nextToken)}"));

        public Task<bool> CompleteAsync(IdempotencyReceiptWrite write, TimeSpan receiptRetention, CancellationToken cancellationToken)
        {
            if (System.Text.Json.JsonSerializer.Deserialize(write.Payload.Span, FeatureServerJsonContext.Default.ReplicaUploadRecord) is { } record)
            {
                _savedRecords.Add(record);
            }

            return Task.FromResult(Interlocked.Increment(ref _completeIndex) > failCount);
        }

        public Task<bool> ExtendAsync(
            IdempotencyReservation reservation, TimeSpan reservationWindow, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task ReleaseAsync(IdempotencyReservation reservation, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class KeyedReservationStore : IIdempotencyReservationStore
    {
        private readonly Dictionary<string, byte[]> _records = new(StringComparer.Ordinal);
        private int _nextToken;

        public Task<byte[]?> FindReceiptAsync(string scopeKey, CancellationToken cancellationToken)
            => Task.FromResult(_records.GetValueOrDefault(scopeKey));

        public Task<IdempotencyReservation?> TryReserveAsync(string scopeKey, TimeSpan reservationWindow, CancellationToken cancellationToken)
            => Task.FromResult<IdempotencyReservation?>(
                new IdempotencyReservation(scopeKey, $"tok-{Interlocked.Increment(ref _nextToken)}"));

        public Task<bool> CompleteAsync(IdempotencyReceiptWrite write, TimeSpan receiptRetention, CancellationToken cancellationToken)
        {
            _records[write.Reservation.ScopeKey] = write.Payload.ToArray();
            return Task.FromResult(true);
        }

        public Task<bool> ExtendAsync(IdempotencyReservation reservation, TimeSpan reservationWindow, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task ReleaseAsync(IdempotencyReservation reservation, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
