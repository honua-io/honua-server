// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// Durable replica state backed directly by IReplicaRepository (Postgres) with no process-local copy,
// so ECS task restarts and multi-task deployments never lose or split offline-sync replica cursors.
internal sealed class RepositoryReplicaStore(IReplicaRepository repository) : IReplicaStore
{
    private readonly IReplicaRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));

    public Task SetAsync(ReplicaState replica, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replica);
        return _repository.UpsertAsync(ToRecord(replica), cancellationToken);
    }

    public async Task<ReplicaState> RegisterAtCurrentGenerationAsync(
        ReplicaState replica,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replica);
        var registered = await _repository
            .RegisterAtCurrentGenerationAsync(ToRecord(replica), cancellationToken)
            .ConfigureAwait(false);
        return ToState(registered);
    }

    public async Task<ReplicaState> RegisterForInitialDownloadAsync(
        ReplicaState replica,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replica);
        var registered = await _repository
            .RegisterForInitialDownloadAsync(ToRecord(replica), cancellationToken)
            .ConfigureAwait(false);
        return ToState(registered);
    }

    public Task<bool> TrySetSyncStateAsync(
        ReplicaState replica,
        long expectedLastSyncGeneration,
        long expectedUploadBaseGeneration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replica);
        return _repository.TryUpdateSyncStateAsync(
            ToRecord(replica), expectedLastSyncGeneration, expectedUploadBaseGeneration, cancellationToken);
    }

    public Task<bool> TrySetResyncTargetAsync(
        string replicaId,
        ResyncTargetUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replicaId);
        return _repository.TryUpdateResyncTargetAsync(replicaId, update, cancellationToken);
    }

    public async Task<ReplicaState?> GetAsync(string replicaId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replicaId);
        var record = await _repository.GetAsync(replicaId, cancellationToken).ConfigureAwait(false);
        return record is null ? null : ToState(record.Value);
    }

    public async Task<IReadOnlyList<ReplicaState>> ListByServiceAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        var records = await _repository.ListByServiceAsync(serviceId, cancellationToken).ConfigureAwait(false);
        if (records.Count == 0)
        {
            return [];
        }

        var states = new ReplicaState[records.Count];
        for (var i = 0; i < records.Count; i++)
        {
            states[i] = ToState(records[i]);
        }

        return states;
    }

    public Task<bool> RemoveAsync(string replicaId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replicaId);
        return _repository.RemoveAsync(replicaId, cancellationToken);
    }

    private static ReplicaRecord ToRecord(ReplicaState state) => new()
    {
        ReplicaId = state.ReplicaId,
        ReplicaName = state.ReplicaName,
        ServiceId = state.ServiceId,
        OwnerId = state.OwnerId,
        SyncModel = state.SyncModel,
        LayerIds = state.LayerIds,
        CreatedAt = state.CreatedAt,
        LastSyncTime = state.LastSyncTime,
        LastSyncGeneration = state.LastSyncGeneration,
        UploadBaseGeneration = state.UploadBaseGeneration,
        ScopeDefinition = state.ScopeDefinition,
        StorageLayerIds = state.StorageLayerIds,
        ResyncTargetGeneration = state.ResyncTargetGeneration,
        ResyncOriginGeneration = state.ResyncOriginGeneration
    };

    private static ReplicaState ToState(ReplicaRecord record) => new(
        record.ReplicaId,
        record.ReplicaName,
        record.ServiceId,
        record.SyncModel,
        record.LayerIds,
        record.CreatedAt,
        record.OwnerId)
    {
        LastSyncTime = record.LastSyncTime,
        LastSyncGeneration = record.LastSyncGeneration,
        UploadBaseGeneration = record.UploadBaseGeneration,
        ScopeDefinition = record.ScopeDefinition,
        StorageLayerIds = record.StorageLayerIds,
        ResyncTargetGeneration = record.ResyncTargetGeneration,
        ResyncOriginGeneration = record.ResyncOriginGeneration
    };
}
