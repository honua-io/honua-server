// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Xunit;

namespace Honua.Core.Tests.Features.FeatureStore;

[Trait("Tier", "Fast")]
public sealed class ScopedChangeFeedServiceTests
{
    private static readonly ScopedChangeFeedBounds WorkArea = new(-122.5, 37.7, -122.3, 37.9);

    [Fact]
    public async Task PullAsync_DeleteAndLeftAreaScope_EmitTombstonesWithoutFeaturePayload()
    {
        var tracker = new FakeChangeTracker(currentGen: 5, compactedThrough: 0);
        tracker.AddChange(1, layerId: 1, objectId: 10, FeatureChangeOperation.Insert);
        tracker.AddChange(2, layerId: 1, objectId: 11, FeatureChangeOperation.Update);
        tracker.AddChange(3, layerId: 1, objectId: 12, FeatureChangeOperation.Delete);

        var source = new FakeFeatureSource();
        source.Put(10, -122.4, 37.8);
        source.Put(11, -121.0, 38.5);
        var service = new ScopedChangeFeedService(tracker, source);

        var response = await service.PullAsync(
            new ScopedChangeFeedRequest { LayerId = 1, AreaScope = WorkArea },
            new FakeAccess(canReadLayer: true));

        response.Status.Should().Be(ScopedChangeFeedStatus.Ok);
        response.Entries.Should().HaveCount(3);
        response.Entries[0].Kind.Should().Be(ScopedChangeKind.Upsert);
        response.Entries[0].Feature.Should().NotBeNull();
        response.Entries[1].Kind.Should().Be(ScopedChangeKind.Tombstone);
        response.Entries[1].TombstoneReason.Should().Be(ScopedTombstoneReason.LeftAreaScope);
        response.Entries[1].Feature.Should().BeNull();
        response.Entries[2].Kind.Should().Be(ScopedChangeKind.Tombstone);
        response.Entries[2].TombstoneReason.Should().Be(ScopedTombstoneReason.Deleted);
        response.Entries[2].Feature.Should().BeNull();
    }

    [Fact]
    public async Task PullAsync_CursorOlderThanCompactionOrRetention_ReturnsResyncRequired()
    {
        var tracker = new FakeChangeTracker(currentGen: 500, compactedThrough: 100);
        var service = new ScopedChangeFeedService(
            tracker,
            new FakeFeatureSource(),
            new ScopedChangeFeedOptions(RetentionGenerations: 200));

        var staleByRetention = await service.PullAsync(
            new ScopedChangeFeedRequest
            {
                LayerId = 1,
                Cursor = new ScopedChangeFeedCursor(AfterGeneration: 250, AfterObjectId: 1).Format()
            },
            new FakeAccess(canReadLayer: true));

        staleByRetention.Status.Should().Be(ScopedChangeFeedStatus.ResyncRequired);
        staleByRetention.ResyncFloorGeneration.Should().Be(300);
        staleByRetention.Entries.Should().BeEmpty();
        staleByRetention.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task PullAsync_NullCursorWhenChangeLogCompacted_ReturnsResyncRequired()
    {
        var tracker = new FakeChangeTracker(currentGen: 50, compactedThrough: 10);
        var service = new ScopedChangeFeedService(tracker, new FakeFeatureSource());

        var response = await service.PullAsync(
            new ScopedChangeFeedRequest { LayerId = 1, Cursor = null },
            new FakeAccess(canReadLayer: true));

        response.Status.Should().Be(ScopedChangeFeedStatus.ResyncRequired);
        response.ResyncFloorGeneration.Should().Be(10);
        response.Entries.Should().BeEmpty();
        response.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task PullAsync_ZeroLayerId_IsAllowedAndTracksLayerZero()
    {
        var tracker = new FakeChangeTracker(currentGen: 1, compactedThrough: 0);
        tracker.AddChange(1, layerId: 0, objectId: 7, FeatureChangeOperation.Insert);
        var source = new FakeFeatureSource();
        source.Put(7, -122.4, 37.8);
        var service = new ScopedChangeFeedService(tracker, source);

        var response = await service.PullAsync(
            new ScopedChangeFeedRequest { LayerId = 0 },
            new FakeAccess(canReadLayer: true));

        response.Status.Should().Be(ScopedChangeFeedStatus.Ok);
        response.Entries.Should().ContainSingle().Which.ObjectId.Should().Be(7);
    }

    [Fact]
    public async Task PullAsync_ConcurrentWritesDuringPaging_ProducesNoGapOrDuplicate()
    {
        var tracker = new FakeChangeTracker(currentGen: 3, compactedThrough: 0);
        tracker.AddChange(1, layerId: 1, objectId: 1, FeatureChangeOperation.Insert);
        tracker.AddChange(2, layerId: 1, objectId: 2, FeatureChangeOperation.Insert);
        tracker.AddChange(3, layerId: 1, objectId: 3, FeatureChangeOperation.Insert);
        var source = new FakeFeatureSource();
        source.Put(1, -122.4, 37.8);
        source.Put(2, -122.4, 37.8);
        source.Put(3, -122.4, 37.8);
        source.Put(4, -122.4, 37.8);
        var service = new ScopedChangeFeedService(tracker, source);
        var access = new FakeAccess(canReadLayer: true);

        var page1 = await service.PullAsync(
            new ScopedChangeFeedRequest { LayerId = 1, PageSize = 2 },
            access);

        tracker.CurrentGeneration = 4;
        tracker.AddChange(4, layerId: 1, objectId: 4, FeatureChangeOperation.Insert);

        var page2 = await service.PullAsync(
            new ScopedChangeFeedRequest { LayerId = 1, PageSize = 2, Cursor = page1.NextCursor },
            access);

        var followUp = await service.PullAsync(
            new ScopedChangeFeedRequest { LayerId = 1, PageSize = 2, Cursor = page2.NextCursor },
            access);

        page1.Entries.Select(e => e.ObjectId).Should().Equal(1, 2);
        page1.HasMore.Should().BeTrue();
        page2.Entries.Select(e => e.ObjectId).Should().Equal(3);
        page2.HasMore.Should().BeFalse();
        page2.ThroughGeneration.Should().Be(3);
        followUp.Entries.Select(e => e.ObjectId).Should().Equal(4);
        followUp.ThroughGeneration.Should().Be(4);
    }

    [Fact]
    public async Task PullAsync_PermissionRevokedBetweenPulls_DeniesAccessWithoutLeakingData()
    {
        var tracker = new FakeChangeTracker(currentGen: 2, compactedThrough: 0);
        tracker.AddChange(1, layerId: 1, objectId: 1, FeatureChangeOperation.Insert);
        tracker.AddChange(2, layerId: 1, objectId: 2, FeatureChangeOperation.Insert);
        var source = new FakeFeatureSource();
        source.Put(1, -122.4, 37.8);
        source.Put(2, -122.4, 37.8);
        var service = new ScopedChangeFeedService(tracker, source);
        var access = new FakeAccess(canReadLayer: true);

        var first = await service.PullAsync(new ScopedChangeFeedRequest { LayerId = 1 }, access);
        first.Status.Should().Be(ScopedChangeFeedStatus.Ok);
        first.Entries.Should().HaveCount(2);

        access.CanReadLayer = false;
        var second = await service.PullAsync(
            new ScopedChangeFeedRequest { LayerId = 1, Cursor = first.NextCursor },
            access);

        second.Status.Should().Be(ScopedChangeFeedStatus.AccessDenied);
        second.Entries.Should().BeEmpty();
        second.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task PullAsync_RowPermissionRevoked_EmitsTombstoneWithoutFeaturePayload()
    {
        var tracker = new FakeChangeTracker(currentGen: 2, compactedThrough: 0);
        tracker.AddChange(1, layerId: 1, objectId: 1, FeatureChangeOperation.Insert);
        tracker.AddChange(2, layerId: 1, objectId: 2, FeatureChangeOperation.Update);
        var source = new FakeFeatureSource();
        source.Put(1, -122.4, 37.8);
        source.Put(2, -122.4, 37.8);
        var access = new FakeAccess(canReadLayer: true) { DeniedObjectIds = [2] };
        var service = new ScopedChangeFeedService(tracker, source);

        var response = await service.PullAsync(new ScopedChangeFeedRequest { LayerId = 1 }, access);

        response.Entries.Should().HaveCount(2);
        response.Entries[0].Kind.Should().Be(ScopedChangeKind.Upsert);
        response.Entries[1].Kind.Should().Be(ScopedChangeKind.Tombstone);
        response.Entries[1].TombstoneReason.Should().Be(ScopedTombstoneReason.PermissionRevoked);
        response.Entries[1].Feature.Should().BeNull();
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("v2:1:1:-")]
    [InlineData("v1:-1:1:-")]
    [InlineData("v1:10:1:5")]
    public async Task PullAsync_MalformedCursor_ThrowsArgumentException(string cursor)
    {
        var service = new ScopedChangeFeedService(new FakeChangeTracker(10, 0), new FakeFeatureSource());

        var act = () => service.PullAsync(
            new ScopedChangeFeedRequest { LayerId = 1, Cursor = cursor },
            new FakeAccess(canReadLayer: true));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private sealed class FakeChangeTracker(long currentGen, long compactedThrough) : IChangeTracker
    {
        private readonly List<FeatureChange> _changes = [];

        public long CurrentGeneration { get; set; } = currentGen;

        public void AddChange(long generation, int layerId, long objectId, FeatureChangeOperation op)
            => _changes.Add(new FeatureChange
            {
                ChangeId = generation,
                Generation = generation,
                LayerId = layerId,
                ObjectId = objectId,
                Operation = op,
                ChangedAt = DateTimeOffset.UtcNow
            });

        public Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CurrentGeneration);

        public Task<long> GetCompactedThroughGenerationAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(compactedThrough);

        public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
            long sinceGeneration, int[] layerIds, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FeatureChange>>(
                _changes.Where(c => c.Generation > sinceGeneration && layerIds.Contains(c.LayerId)).ToList());

        public Task<IReadOnlyList<FeatureChange>> GetChangesInWindowAsync(
            long sinceGeneration, long throughGeneration, int[] layerIds, string? excludeOriginReplicaId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FeatureChange>>(
                _changes.Where(c => c.Generation > sinceGeneration && c.Generation <= throughGeneration && layerIds.Contains(c.LayerId)).ToList());
    }

    private sealed class FakeFeatureSource : IScopedChangeFeatureSource
    {
        private readonly Dictionary<long, (Feature Feature, double X, double Y)> _rows = [];

        public void Put(long id, double x, double y)
            => _rows[id] = (Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty), x, y);

        public ValueTask<Feature?> GetCurrentFeatureAsync(int layerId, long objectId, CancellationToken cancellationToken)
            => ValueTask.FromResult<Feature?>(_rows.TryGetValue(objectId, out var row) ? row.Feature : null);

        public bool IsWithinBounds(Feature feature, ScopedChangeFeedBounds bounds)
        {
            if (!_rows.TryGetValue(feature.Id, out var row))
            {
                return false;
            }

            return row.X >= bounds.MinX && row.X <= bounds.MaxX
                   && row.Y >= bounds.MinY && row.Y <= bounds.MaxY;
        }
    }

    private sealed class FakeAccess(bool canReadLayer) : IScopedChangeAccessEvaluator
    {
        public bool CanReadLayer { get; set; } = canReadLayer;

        public HashSet<long> DeniedObjectIds { get; init; } = [];

        public ValueTask<bool> CanReadLayerAsync(int layerId, CancellationToken cancellationToken)
            => ValueTask.FromResult(CanReadLayer);

        public bool CanReadFeature(Feature feature) => !DeniedObjectIds.Contains(feature.Id);
    }
}
