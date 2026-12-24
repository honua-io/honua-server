// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.GeoServices.UnitTests.Source.FeatureServer;

public sealed class RepositoryReplicaStoreTests
{
    [UnitTest]
    public async Task SetAndGet_RoundTripsThroughRepositoryWithoutProcessMemoryState()
    {
        var repository = new InMemoryReplicaRepository();
        var taskA = new RepositoryReplicaStore(repository);
        var taskB = new RepositoryReplicaStore(repository);
        var createdAt = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var replica = new ReplicaState(
            ReplicaId: "rep-1",
            ReplicaName: "Field Crew",
            ServiceId: "parcels",
            SyncModel: "perReplica",
            LayerIds: [0, 1],
            CreatedAt: createdAt,
            OwnerId: "user-1")
        {
            LastSyncTime = createdAt,
            LastSyncGeneration = 10,
            UploadBaseGeneration = 4,
            ScopeDefinition = """{"geometryType":"esriGeometryEnvelope"}"""
        };

        await taskA.SetAsync(replica);

        var loadedOnTaskB = await taskB.GetAsync("rep-1");
        loadedOnTaskB.Should().NotBeNull();
        loadedOnTaskB!.ReplicaId.Should().Be("rep-1");
        loadedOnTaskB.ReplicaName.Should().Be("Field Crew");
        loadedOnTaskB.ServiceId.Should().Be("parcels");
        loadedOnTaskB.OwnerId.Should().Be("user-1");
        loadedOnTaskB.LayerIds.Should().Equal(0, 1);
        loadedOnTaskB.LastSyncGeneration.Should().Be(10);
        loadedOnTaskB.UploadBaseGeneration.Should().Be(4);
        loadedOnTaskB.ScopeDefinition.Should().Be(replica.ScopeDefinition);
    }

    [UnitTest]
    public async Task TrySetSyncStateAsync_CompareAndSet_PreventsStaleCursorRegressionAcrossTasks()
    {
        var repository = new InMemoryReplicaRepository();
        var taskA = new RepositoryReplicaStore(repository);
        var taskB = new RepositoryReplicaStore(repository);
        var initial = new ReplicaState("rep-cas", "CAS", "parcels", "perReplica", [0], DateTimeOffset.UtcNow)
        {
            LastSyncGeneration = 5,
            UploadBaseGeneration = 2
        };
        await taskA.SetAsync(initial);

        var advanced = initial with { LastSyncGeneration = 9, UploadBaseGeneration = 5 };
        (await taskA.TrySetSyncStateAsync(advanced, expectedLastSyncGeneration: 5, expectedUploadBaseGeneration: 2))
            .Should().BeTrue();

        var stale = initial with { LastSyncGeneration = 7, UploadBaseGeneration = 3 };
        (await taskB.TrySetSyncStateAsync(stale, expectedLastSyncGeneration: 5, expectedUploadBaseGeneration: 2))
            .Should().BeFalse();

        var current = await taskB.GetAsync("rep-cas");
        current!.LastSyncGeneration.Should().Be(9);
        current.UploadBaseGeneration.Should().Be(5);
    }

    [UnitTest]
    public async Task ListByServiceAndRemove_ReflectsAuthoritativeRepositoryStateAcrossTasks()
    {
        var repository = new InMemoryReplicaRepository();
        var taskA = new RepositoryReplicaStore(repository);
        var taskB = new RepositoryReplicaStore(repository);
        var now = DateTimeOffset.UtcNow;

        await taskA.SetAsync(new ReplicaState("r1", "One", "svc-a", "perReplica", [0], now));
        await taskA.SetAsync(new ReplicaState("r2", "Two", "svc-a", "perReplica", [0], now.AddMinutes(1)));
        await taskA.SetAsync(new ReplicaState("r3", "Other", "svc-b", "perReplica", [0], now));

        (await taskB.ListByServiceAsync("svc-a")).Select(r => r.ReplicaId).Should().BeEquivalentTo(["r1", "r2"]);
        (await taskA.RemoveAsync("r1")).Should().BeTrue();
        (await taskB.GetAsync("r1")).Should().BeNull();
        (await taskB.ListByServiceAsync("svc-a")).Select(r => r.ReplicaId).Should().Equal(["r2"]);
    }

    private sealed class InMemoryReplicaRepository : IReplicaRepository
    {
        private readonly Dictionary<string, ReplicaRecord> _rows = new(StringComparer.OrdinalIgnoreCase);

        public Task UpsertAsync(ReplicaRecord record, CancellationToken cancellationToken = default)
        {
            _rows[record.ReplicaId] = record;
            return Task.CompletedTask;
        }

        public Task<ReplicaRecord> RegisterAtCurrentGenerationAsync(
            ReplicaRecord record,
            CancellationToken cancellationToken = default)
        {
            var registered = record with { LastSyncGeneration = 42 };
            _rows[registered.ReplicaId] = registered;
            return Task.FromResult(registered);
        }

        public Task<bool> TryUpdateSyncStateAsync(
            ReplicaRecord record,
            long expectedLastSyncGeneration,
            long expectedUploadBaseGeneration,
            CancellationToken cancellationToken = default)
        {
            if (!_rows.TryGetValue(record.ReplicaId, out var existing)
                || existing.LastSyncGeneration != expectedLastSyncGeneration
                || existing.UploadBaseGeneration != expectedUploadBaseGeneration)
            {
                return Task.FromResult(false);
            }

            _rows[record.ReplicaId] = existing with
            {
                LastSyncTime = record.LastSyncTime,
                LastSyncGeneration = record.LastSyncGeneration,
                UploadBaseGeneration = record.UploadBaseGeneration,
                ResyncTargetGeneration = record.ResyncTargetGeneration,
                ResyncOriginGeneration = record.ResyncOriginGeneration
            };
            return Task.FromResult(true);
        }

        public Task<bool> TryUpdateResyncTargetAsync(
            string replicaId,
            ResyncTargetUpdate update,
            CancellationToken cancellationToken = default)
        {
            if (!_rows.TryGetValue(replicaId, out var existing) ||
                existing.ResyncTargetGeneration != update.Expected)
            {
                return Task.FromResult(false);
            }

            _rows[replicaId] = existing with { ResyncTargetGeneration = update.Next, ResyncOriginGeneration = update.NextOrigin };
            return Task.FromResult(true);
        }

        public Task<ReplicaRecord?> GetAsync(string replicaId, CancellationToken cancellationToken = default)
            => Task.FromResult(_rows.TryGetValue(replicaId, out var record) ? (ReplicaRecord?)record : null);

        public Task<IReadOnlyList<ReplicaRecord>> ListByServiceAsync(string serviceId, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ReplicaRecord> list = _rows.Values
                .Where(r => string.Equals(r.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return Task.FromResult(list);
        }

        public Task<bool> RemoveAsync(string replicaId, CancellationToken cancellationToken = default)
            => Task.FromResult(_rows.Remove(replicaId));
    }
}
