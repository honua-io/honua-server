// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Domain;

public enum VersionSessionMode
{
    Read = 0,

    Edit = 1,
}

public readonly record struct VersionSessionInfo
{
    public required Guid SessionId { get; init; }

    public required Guid VersionId { get; init; }

    public required VersionSessionMode Mode { get; init; }

    public required string Owner { get; init; }

    public required DateTimeOffset AcquiredAt { get; init; }

    public required DateTimeOffset LastHeartbeatAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public required long Moment { get; init; }
}

public readonly record struct VersionSessionRequest
{
    public required Guid VersionId { get; init; }

    public required VersionSessionMode Mode { get; init; }

    public required string Owner { get; init; }

    public Guid? SessionId { get; init; }

    public TimeSpan? LeaseDuration { get; init; }
}

public readonly record struct VersionStopSessionRequest
{
    public required Guid VersionId { get; init; }

    public required VersionSessionMode Mode { get; init; }

    public required string Owner { get; init; }

    public Guid? SessionId { get; init; }
}

public readonly record struct VersionPurgeLockRequest(
    Guid VersionId,
    string PurgedBy,
    string? LockOwnerFilter = null);

public readonly record struct VersionPurgeLockResult
{
    public required int PurgedSessionCount { get; init; }

    public required bool LockReleased { get; init; }

    public required long Moment { get; init; }
}
