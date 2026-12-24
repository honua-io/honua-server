// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class ReplicaSyncServiceUploadFilterTests
{
    [UnitTest]
    public async Task ApplyUpload_UpdateAndDeleteEdits_PassesUploadedObjectIdsToChangeTracker()
    {
        var tracker = new RecordingChangeTracker(
            new FeatureChange
            {
                ChangeId = 1,
                Generation = 12,
                LayerId = 10,
                ObjectId = 42,
                Operation = FeatureChangeOperation.Update,
                ChangedAt = DateTimeOffset.UtcNow
            });
        var service = CreateService(tracker);
        var edits = ImmutableArray.Create(
            new ReplicaUploadEdit(FeatureEditOperationKind.Create, ObjectId: null, Payload: null),
            new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: 42, Payload: null),
            new ReplicaUploadEdit(FeatureEditOperationKind.Delete, ObjectId: 7, Payload: null));
        var request = CreateRequest(edits);

        var report = await service.ApplyUploadAsync(request, new CountingEditApplier());

        report.Success.Should().BeTrue();
        tracker.LastObjectIdFilter.Should().NotBeNull();
        tracker.LastObjectIdFilter.Should().BeEquivalentTo(new long[] { 42, 7 });

        // The server-side change to objectid 42 since the base generation is still detected through
        // the filtered probe (last-write-wins: the conflicting edit remains applied).
        report.Conflicts.Should().HaveCount(1);
        report.Conflicts[0].ObjectId.Should().Be(42);
        report.Conflicts[0].Applied.Should().BeTrue();
    }

    [UnitTest]
    public async Task ApplyUpload_CreateOnlyEdits_DoesNotQueryChangeTracker()
    {
        var tracker = new RecordingChangeTracker();
        var service = CreateService(tracker);
        var edits = ImmutableArray.Create(
            new ReplicaUploadEdit(FeatureEditOperationKind.Create, ObjectId: null, Payload: null));
        var request = CreateRequest(edits);

        var report = await service.ApplyUploadAsync(request, new CountingEditApplier());

        report.Success.Should().BeTrue();
        tracker.FilteredCalls.Should().Be(0, "creates use server-assigned ids and cannot conflict");
    }

    [UnitTest]
    public async Task ApplyUpload_RollbackOnFailureRequested_FlowsThroughToEditApplier()
    {
        // The protocol adapter's rollbackOnFailure=true must reach the edit applier so the shared edit
        // pipeline applies each layer's batch atomically.
        var tracker = new RecordingChangeTracker();
        var service = CreateService(tracker);
        var applier = new CountingEditApplier();
        var edits = ImmutableArray.Create(
            new ReplicaUploadEdit(FeatureEditOperationKind.Create, ObjectId: null, Payload: null));
        var request = CreateRequest(edits, rollbackOnFailure: true);

        var report = await service.ApplyUploadAsync(request, applier);

        report.Success.Should().BeTrue();
        applier.LastRollbackOnFailure.Should().BeTrue();
    }

    [UnitTest]
    public async Task ApplyUpload_RollbackOnFailureDefault_DoesNotRequestAtomicApply()
    {
        var tracker = new RecordingChangeTracker();
        var service = CreateService(tracker);
        var applier = new CountingEditApplier();
        var edits = ImmutableArray.Create(
            new ReplicaUploadEdit(FeatureEditOperationKind.Create, ObjectId: null, Payload: null));
        var request = CreateRequest(edits);

        await service.ApplyUploadAsync(request, applier);

        applier.LastRollbackOnFailure.Should().BeFalse("rollbackOnFailure defaults to false (best-effort per-row)");
    }

    [UnitTest]
    public async Task ApplyUpload_PassesExcludeOriginReplicaId_SoOwnLaterWriteDoesNotHidePeerEdit()
    {
        var (tracker, capturedExclude) = CreateOriginAwareTracker(
            PeerChange(11, "replica-2"),
            PeerChange(12, "replica-1"));
        var service = new ReplicaSyncService(tracker, new NoReviewConflictRepository(), NullLogger<ReplicaSyncService>.Instance);
        var edits = ImmutableArray.Create(
            new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: 42, Payload: null));

        var report = await service.ApplyUploadAsync(CreateRequest(edits), new CountingEditApplier());

        capturedExclude().Should().Be("replica-1");
        report.Conflicts.Should().ContainSingle(c => c.ObjectId == 42 && c.ServerOperation == FeatureChangeOperation.Update);
    }

    [UnitTest]
    public async Task ApplyUpload_ManualReviewRequestedWithoutReviewSupport_UsesLwwAttributionAndSnapshotPreconditions()
    {
        var (tracker, _) = CreateOriginAwareTracker(PeerChange(11, "replica-2"));
        var capturer = CreateSplitTokenCapturer();
        var service = new ReplicaSyncService(tracker, new NoReviewConflictRepository(), NullLogger<ReplicaSyncService>.Instance);
        var applier = new CountingEditApplier();
        var edits = ImmutableArray.Create(
            new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: 99, Payload: null),
            new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: 42, Payload: null));
        var request = new ReplicaSyncRequest(
            ReplicaId: "replica-1",
            ServiceId: "svc-1",
            Direction: ReplicaSyncDirection.Upload,
            BaseGeneration: 10,
            LayerEdits: ImmutableArray.Create(new ReplicaUploadLayerEdits(PublicLayerId: 0, StorageLayerId: 10, edits)),
            LastWriteWins: false);

        var report = await service.ApplyUploadAsync(request, applier, serverStateCapturer: capturer);

        applier.LastDispatchedObjectIds.Should().Equal([99L, 42L]);
        applier.LastPreconditions.Should().ContainSingle(p => p.ObjectId == 42 && p.ExpectedStateToken == "tok-live");
        report.Conflicts.Should().ContainSingle(c => c.ObjectId == 42 && c.Applied);
    }

    [UnitTheory]
    [InlineData(FeatureEditOperationKind.Update, FeatureChangeOperation.Update, ReplicaConflictType.UpdateDelete)]
    [InlineData(FeatureEditOperationKind.Delete, FeatureChangeOperation.Update, ReplicaConflictType.DeleteDelete)]
    [InlineData(FeatureEditOperationKind.Delete, FeatureChangeOperation.Insert, ReplicaConflictType.DeleteDelete)]
    public async Task ApplyUpload_ConflictingRowNoLongerReadsThroughTheLayer_IsRecordedAsAServerDelete(
        FeatureEditOperationKind clientEdit, FeatureChangeOperation serverChange, ReplicaConflictType expected)
    {
        var (tracker, _) = CreateOriginAwareTracker(PeerChange(11, "replica-2") with { Operation = serverChange });
        var capturer = Substitute.For<IReplicaServerStateCapturer>();
        capturer.CaptureTokensAsync(default, default).ReturnsForAnyArgs(new Dictionary<long, ReplicaConflictStateTokenCapture>());
        capturer.CaptureAsync(default, default)
            .ReturnsForAnyArgs(new Dictionary<(int PublicLayerId, long ObjectId), ReplicaConflictServerStateCapture>());
        var conflicts = Substitute.For<IReplicaConflictRepository>();
        conflicts.SupportsConflictReview.Returns(true);
        var service = new ReplicaSyncService(tracker, conflicts, NullLogger<ReplicaSyncService>.Instance);
        var edits = ImmutableArray.Create(new ReplicaUploadEdit(clientEdit, ObjectId: 42, Payload: null));

        var report = await service.ApplyUploadAsync(CreateRequest(edits), new CountingEditApplier(), serverStateCapturer: capturer);

        report.Conflicts.Should().ContainSingle().Which.ConflictType.Should().Be(expected);
        await conflicts.Received().TryUpdateDetectionStateAsync(
            Arg.Is<ReplicaConflictDetectionUpdate>(update => update.ConflictType == expected), Arg.Any<CancellationToken>());
    }

    private static FeatureChange PeerChange(long generation, string originReplicaId) => new()
    {
        ChangeId = generation,
        Generation = generation,
        LayerId = 10,
        ObjectId = 42,
        Operation = FeatureChangeOperation.Update,
        OriginReplicaId = originReplicaId,
        ChangedAt = DateTimeOffset.UtcNow
    };

    private static (IChangeTracker Tracker, Func<string?> LastExclude) CreateOriginAwareTracker(params FeatureChange[] changes)
    {
        string? excludeSeen = null;
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(99L);
        tracker.GetChangesSinceAsync(
                Arg.Any<long>(),
                Arg.Any<int[]>(),
                Arg.Any<IReadOnlySet<long>?>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var since = call.ArgAt<long>(0);
                var ids = call.ArgAt<IReadOnlySet<long>?>(2);
                var exclude = call.ArgAt<string?>(3);
                excludeSeen = exclude;
                IReadOnlyList<FeatureChange> collapsed = changes
                    .Where(c => c.Generation > since)
                    .Where(c => exclude is null || !string.Equals(c.OriginReplicaId, exclude, StringComparison.Ordinal))
                    .Where(c => ids is null || ids.Contains(c.ObjectId))
                    .GroupBy(c => (c.LayerId, c.ObjectId))
                    .Select(g => g.OrderByDescending(c => c.Generation).First())
                    .ToArray();
                return Task.FromResult(collapsed);
            });
        return (tracker, () => excludeSeen);
    }

    private static SplitTokenStateCapturer CreateSplitTokenCapturer() => new(
        earlyTokens: new Dictionary<long, ReplicaConflictStateTokenCapture>
        {
            [42] = new("tok-early", 42),
        },
        capturedStates: new Dictionary<(int PublicLayerId, long ObjectId), ReplicaConflictServerStateCapture>
        {
            [(0, 42)] = new("{\"name\":\"live\"}", "tok-live"),
        });

    private static ReplicaSyncService CreateService(RecordingChangeTracker tracker)
        => new(tracker, new NoReviewConflictRepository(), NullLogger<ReplicaSyncService>.Instance);

    private static ReplicaSyncRequest CreateRequest(
        ImmutableArray<ReplicaUploadEdit> edits,
        bool rollbackOnFailure = false) => new(
        ReplicaId: "replica-1",
        ServiceId: "svc-1",
        Direction: ReplicaSyncDirection.Upload,
        BaseGeneration: 10,
        LayerEdits: ImmutableArray.Create(new ReplicaUploadLayerEdits(PublicLayerId: 0, StorageLayerId: 10, edits)),
        RollbackOnFailure: rollbackOnFailure);

    private sealed class RecordingChangeTracker : IChangeTracker
    {
        private readonly FeatureChange[] _changes;

        public RecordingChangeTracker(params FeatureChange[] changes) => _changes = changes;

        public int FilteredCalls { get; private set; }

        public IReadOnlySet<long>? LastObjectIdFilter { get; private set; }

        public Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(99L);

        public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
            long sinceGeneration,
            int[] layerIds,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FeatureChange>>(_changes);

        public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
            long sinceGeneration,
            int[] layerIds,
            IReadOnlySet<long>? objectIds,
            CancellationToken cancellationToken = default)
        {
            FilteredCalls++;
            LastObjectIdFilter = objectIds;
            var filtered = objectIds is null
                ? _changes
                : _changes.Where(change => objectIds.Contains(change.ObjectId)).ToArray();
            return Task.FromResult<IReadOnlyList<FeatureChange>>(filtered);
        }
    }

    private sealed class CountingEditApplier : IReplicaEditApplier
    {
        public bool? LastRollbackOnFailure { get; private set; }

        public ImmutableArray<long?> LastDispatchedObjectIds { get; private set; } = ImmutableArray<long?>.Empty;

        public ImmutableArray<FeatureEditPrecondition> LastPreconditions { get; private set; } = ImmutableArray<FeatureEditPrecondition>.Empty;

        public Task<ReplicaLayerApplyResult> ApplyAsync(
            ReplicaLayerEditBatch batch,
            CancellationToken cancellationToken = default)
        {
            LastRollbackOnFailure = batch.RollbackOnFailure;
            LastDispatchedObjectIds = batch.Edits.Select(e => e.ObjectId).ToImmutableArray();
            LastPreconditions = batch.Preconditions;
            var edits = batch.Edits;
            var result = new ReplicaLayerApplyResult(
                batch.PublicLayerId,
                AppliedAdds: edits.Count(edit => edit.Kind == FeatureEditOperationKind.Create),
                AppliedUpdates: edits.Count(edit => edit.Kind == FeatureEditOperationKind.Update),
                AppliedDeletes: edits.Count(edit => edit.Kind == FeatureEditOperationKind.Delete),
                Failed: false,
                FailureMessage: null,
                CommittedEditIndexes: Enumerable.Range(0, edits.Length)
                    .Where(slot => edits[slot].Kind != FeatureEditOperationKind.Create)
                    .ToImmutableArray());
            return Task.FromResult(result);
        }
    }

    private sealed class NoReviewConflictRepository : IReplicaConflictRepository
    {
        public bool SupportsConflictReview => false;

        public Task UpsertAsync(ReplicaConflictRecord record, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<ReplicaConflictRecord>> ListByReplicaAsync(
            string replicaId,
            ReplicaConflictStatus? status = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ReplicaConflictRecord>>([]);

        public Task<ReplicaConflictRecord?> GetAsync(string conflictId, CancellationToken cancellationToken = default)
            => Task.FromResult<ReplicaConflictRecord?>(null);

        public Task<bool> TryUpdateDetectionStateAsync(
            ReplicaConflictDetectionUpdate update,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> TryUpdateFinalizationStateAsync(
            ReplicaConflictFinalizationUpdate update,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> TryTakeOverClaimAsync(
            string conflictId,
            string resolvedBy,
            ReplicaConflictResolutionAction action,
            DateTimeOffset expectedResolvedAt,
            DateTimeOffset newResolvedAt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> TryReleaseClaimAsync(
            string conflictId,
            string resolvedBy,
            ReplicaConflictResolutionAction action,
            DateTimeOffset resolvedAt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<ReplicaConflictResolutionOutcome> ResolveAsync(
            ReplicaConflictResolution resolution,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ReplicaConflictResolutionOutcome(null, false));
    }

    private sealed class SplitTokenStateCapturer(
        IReadOnlyDictionary<long, ReplicaConflictStateTokenCapture> earlyTokens,
        IReadOnlyDictionary<(int PublicLayerId, long ObjectId), ReplicaConflictServerStateCapture> capturedStates)
        : IReplicaServerStateCapturer
    {
        public Task<IReadOnlyDictionary<(int PublicLayerId, long ObjectId), ReplicaConflictServerStateCapture>> CaptureAsync(
            ImmutableArray<ReplicaConflictCaptureTarget> targets,
            CancellationToken cancellationToken = default)
            => Task.FromResult(capturedStates);

        public Task<IReadOnlyDictionary<long, ReplicaConflictStateTokenCapture>> CaptureTokensAsync(
            ImmutableArray<ReplicaConflictCaptureTarget> targets,
            CancellationToken cancellationToken = default)
            => Task.FromResult(earlyTokens);
    }
}
