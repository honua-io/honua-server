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

public sealed class ReplicaHardeningTests
{
    [UnitTest]
    public async Task ApplyUpload_ManualReviewWithholdsAllEdits_ReportsLayerFailure()
    {
        var tracker = CreatePeerConflictTracker();
        var capturer = CreateCapturer(new Dictionary<long, ReplicaConflictStateTokenCapture>());
        var conflicts = Substitute.For<IReplicaConflictRepository>();
        conflicts.SupportsConflictReview.Returns(true);
        var applier = Substitute.For<IReplicaEditApplier>();
        var service = new ReplicaSyncService(tracker, conflicts, NullLogger<ReplicaSyncService>.Instance);

        var report = await service.ApplyUploadAsync(
            CreateManualReviewUploadRequest(
                new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: 42, Payload: null),
                new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: 99, Payload: null)),
            applier,
            serverStateCapturer: capturer);

        report.Success.Should().BeFalse();
        report.LayerResults.Should().ContainSingle(r => r.Failed && !string.IsNullOrWhiteSpace(r.FailureMessage));
        await applier.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default);
    }

    [UnitTest]
    public async Task ApplyUpload_LastWriteWinsRepeatedBoundTarget_ReportsLayerFailure()
    {
        var tracker = CreatePeerConflictTracker();
        var capturer = CreateCapturer(new Dictionary<long, ReplicaConflictStateTokenCapture>
        {
            [42] = new ReplicaConflictStateTokenCapture("tok-42", 42)
        });
        var conflicts = Substitute.For<IReplicaConflictRepository>();
        conflicts.SupportsConflictReview.Returns(false);
        var applier = Substitute.For<IReplicaEditApplier>();
        var service = new ReplicaSyncService(tracker, conflicts, NullLogger<ReplicaSyncService>.Instance);

        var report = await service.ApplyUploadAsync(
            CreateLastWriteWinsUploadRequest(
                new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: 42, Payload: null),
                new ReplicaUploadEdit(FeatureEditOperationKind.Delete, ObjectId: 42, Payload: null)),
            applier,
            serverStateCapturer: capturer);

        report.Success.Should().BeFalse();
        report.LayerResults.Should().ContainSingle(r => r.Failed && !string.IsNullOrWhiteSpace(r.FailureMessage));
        await applier.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default);
    }

    [UnitTest]
    public async Task ReadPage_DeltaSplitsWithinSingleGeneration_TracksObjectIdContinuation()
    {
        var (tracker, capturedWindows) = CreateSingleGenerationTracker();
        var pages = CreateSingleFeaturePages();
        var source = CreateReadSource(pages);
        var reader = new ReplicaReadService(tracker);

        var page1 = await reader.ReadPageAsync(
            new ReplicaReadPage { Source = source, PageSize = 2, Checkpoint = 4 }, CancellationToken.None);
        page1.Should().NotBeNull();
        page1!.Continuation!.Value.Cursor.Should().Be(5);
        page1.Continuation.Value.AfterObjectId.Should().Be(20);

        await reader.ReadPageAsync(
            new ReplicaReadPage { Source = source, PageSize = 2, Continuation = page1.Continuation }, CancellationToken.None);

        capturedWindows.Should().HaveCount(2);
        capturedWindows[1].SinceGeneration.Should().Be(4);
        capturedWindows[1].AfterGeneration.Should().Be(5);
        capturedWindows[1].AfterObjectId.Should().Be(20);
    }

    [UnitTest]
    public async Task ReadPage_CompactionAdvancesDuringDeltaRead_ReturnsNull()
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);
        tracker.GetCompactedThroughGenerationAsync(Arg.Any<CancellationToken>()).Returns(0L, 12L);
        tracker.GetChangesInWindowAsync(Arg.Any<FeatureChangeWindow>(), Arg.Any<CancellationToken>())
            .Returns([CreateChange(1, 15, 10)]);

        var reader = new ReplicaReadService(tracker);
        var result = await reader.ReadPageAsync(
            new ReplicaReadPage { Source = CreateReadSource(Substitute.For<IPagedFeatureReader>()), PageSize = 10, Checkpoint = 5 },
            CancellationToken.None);

        result.Should().BeNull();
    }

    [UnitTest]
    public async Task ReadPage_MidGenerationCompactedThroughCursorBeforeRead_ReturnsNull()
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        tracker.GetCompactedThroughGenerationAsync(Arg.Any<CancellationToken>()).Returns(5L);
        var continuation = new ReplicaPosition(ReplicaReadKind.Delta, ThroughGeneration: 10, Cursor: 5)
        {
            MaximumObjectId = ReplicaPosition.EncodeDeltaObjectId(20)
        };

        var result = await new ReplicaReadService(tracker).ReadPageAsync(
            new ReplicaReadPage { Source = CreateReadSource(Substitute.For<IPagedFeatureReader>()), PageSize = 2, Continuation = continuation },
            CancellationToken.None);

        result.Should().BeNull();
        await tracker.DidNotReceiveWithAnyArgs().GetChangesInWindowAsync(default!, default);
    }

    [UnitTest]
    public async Task ReadPage_MidGenerationCompactedThroughCursorAfterRead_ReturnsNull()
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        tracker.GetCompactedThroughGenerationAsync(Arg.Any<CancellationToken>()).Returns(0L, 5L);
        tracker.GetChangesInWindowAsync(Arg.Any<FeatureChangeWindow>(), Arg.Any<CancellationToken>())
            .Returns([CreateChange(3, 5, 30)]);
        var continuation = new ReplicaPosition(ReplicaReadKind.Delta, ThroughGeneration: 10, Cursor: 5)
        {
            MaximumObjectId = ReplicaPosition.EncodeDeltaObjectId(20)
        };

        var result = await new ReplicaReadService(tracker).ReadPageAsync(
            new ReplicaReadPage { Source = CreateReadSource(Substitute.For<IPagedFeatureReader>()), PageSize = 2, Continuation = continuation },
            CancellationToken.None);

        result.Should().BeNull();
    }

    private static IChangeTracker CreatePeerConflictTracker()
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(12L);
        tracker.GetChangesSinceAsync(
            Arg.Any<long>(), Arg.Any<int[]>(), Arg.Any<IReadOnlySet<long>?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([
                new FeatureChange
                {
                    ChangeId = 1,
                    Generation = 11,
                    LayerId = 10,
                    ObjectId = 42,
                    Operation = FeatureChangeOperation.Update,
                    OriginReplicaId = "replica-2",
                    ChangedAt = DateTimeOffset.UtcNow
                }
            ]);
        return tracker;
    }

    private static IReplicaServerStateCapturer CreateCapturer(
        IReadOnlyDictionary<long, ReplicaConflictStateTokenCapture> tokens)
    {
        var capturer = Substitute.For<IReplicaServerStateCapturer>();
        capturer.CaptureTokensAsync(default, default).ReturnsForAnyArgs(tokens);
        capturer.CaptureAsync(default, default)
            .ReturnsForAnyArgs(new Dictionary<(int PublicLayerId, long ObjectId), ReplicaConflictServerStateCapture>());
        return capturer;
    }

    private static ReplicaSyncRequest CreateManualReviewUploadRequest(params ReplicaUploadEdit[] edits) => new(
        ReplicaId: "replica-1", ServiceId: "svc-1", Direction: ReplicaSyncDirection.Upload, BaseGeneration: 10,
        LayerEdits: [new ReplicaUploadLayerEdits(PublicLayerId: 0, StorageLayerId: 10, [.. edits])],
        LastWriteWins: false, RollbackOnFailure: false);

    private static ReplicaSyncRequest CreateLastWriteWinsUploadRequest(params ReplicaUploadEdit[] edits) => new(
        ReplicaId: "replica-1", ServiceId: "svc-1", Direction: ReplicaSyncDirection.Upload, BaseGeneration: 10,
        LayerEdits: [new ReplicaUploadLayerEdits(PublicLayerId: 0, StorageLayerId: 10, [.. edits])],
        LastWriteWins: true, RollbackOnFailure: false);

    private static (IChangeTracker Tracker, List<FeatureChangeWindow> Windows) CreateSingleGenerationTracker()
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        tracker.GetCompactedThroughGenerationAsync(Arg.Any<CancellationToken>()).Returns(0L);
        var windows = new List<FeatureChangeWindow>();
        tracker.GetChangesInWindowAsync(Arg.Do<FeatureChangeWindow>(windows.Add), Arg.Any<CancellationToken>())
            .Returns([CreateChange(1, 5, 10), CreateChange(2, 5, 20), CreateChange(3, 5, 30)], [CreateChange(3, 5, 30)]);
        return (tracker, windows);
    }

    private static IPagedFeatureReader CreateSingleFeaturePages()
    {
        var pages = Substitute.For<IPagedFeatureReader>();
        pages.QueryPageAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(PagedQueryResult<Feature>.Create(
                [new Feature { Id = 10, Geometry = null, Attributes = ImmutableDictionary<string, object?>.Empty }],
                hasMoreResults: false));
        return pages;
    }

    private static ReplicaReadSource CreateReadSource(IPagedFeatureReader pages) => new()
    {
        ObjectIds = Substitute.For<IFeatureReader>(),
        Pages = pages,
        LayerId = 1,
        Query = default
    };

    private static FeatureChange CreateChange(long changeId, long generation, long objectId) => new()
    {
        ChangeId = changeId,
        Generation = generation,
        LayerId = 1,
        ObjectId = objectId,
        Operation = FeatureChangeOperation.Insert,
        ChangedAt = DateTimeOffset.UtcNow
    };
}
