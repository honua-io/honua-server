// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

public interface IReplicaConflictResolutionApplier
{
    Task<ReplicaConflictApplyResult> ApplyAsync(
        ReplicaConflictResolutionCommand command,
        CancellationToken cancellationToken = default);

    Task<ReplicaConflictRowSnapshot> CaptureStateTokenAsync(
        ReplicaConflictRow row,
        CancellationToken cancellationToken = default);
}

public sealed record ReplicaConflictRow
{
    public required string ServiceId { get; init; }

    public required int PublicLayerId { get; init; }

    public required int StorageLayerId { get; init; }

    public required long ObjectId { get; init; }
}

public readonly record struct ReplicaConflictRowSnapshot(
    bool Exists,
    string? StateToken,
    string? StateJson)
{
    public bool HiddenByLayerFilter { get; init; }
}
