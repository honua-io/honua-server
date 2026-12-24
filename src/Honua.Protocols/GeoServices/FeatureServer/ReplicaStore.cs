// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal interface IReplicaStore
{
    Task SetAsync(ReplicaState replica, CancellationToken cancellationToken = default);

    async Task<ReplicaState> RegisterAtCurrentGenerationAsync(
        ReplicaState replica,
        CancellationToken cancellationToken = default)
    {
        await SetAsync(replica, cancellationToken).ConfigureAwait(false);
        return replica;
    }

    async Task<ReplicaState> RegisterForInitialDownloadAsync(
        ReplicaState replica,
        CancellationToken cancellationToken = default)
    {
        var registered = await RegisterAtCurrentGenerationAsync(replica, cancellationToken).ConfigureAwait(false);
        return registered with { ResyncTargetGeneration = registered.LastSyncGeneration };
    }

    Task<bool> TrySetSyncStateAsync(
        ReplicaState replica,
        long expectedLastSyncGeneration,
        long expectedUploadBaseGeneration,
        CancellationToken cancellationToken = default);

    Task<bool> TrySetResyncTargetAsync(
        string replicaId,
        ResyncTargetUpdate update,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    Task<ReplicaState?> GetAsync(string replicaId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ReplicaState>> ListByServiceAsync(string serviceId, CancellationToken cancellationToken = default);

    Task<bool> RemoveAsync(string replicaId, CancellationToken cancellationToken = default);
}

internal sealed record ReplicaState(
    string ReplicaId,
    string ReplicaName,
    string ServiceId,
    string SyncModel,
    int[] LayerIds,
    DateTimeOffset CreatedAt,
    string? OwnerId = null)
{
    public DateTimeOffset LastSyncTime { get; init; } = CreatedAt;

    public long LastSyncGeneration { get; init; }

    public long UploadBaseGeneration { get; init; }

    public string? ScopeDefinition { get; init; }

    public int[]? StorageLayerIds { get; init; }

    public long? ResyncTargetGeneration { get; init; }

    public long? ResyncOriginGeneration { get; init; }
}
