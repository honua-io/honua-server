// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.Models;

public sealed record SceneUsageResponse
{
    public required SceneBudgetLimits Limits { get; init; }

    public required SceneInFlightUsage InFlight { get; init; }

    public required SceneStorageUsage Storage { get; init; }

    public long UnmeteredScenes { get; init; }
}

public sealed record SceneBudgetLimits
{
    public long MaxOutputBytes { get; init; }

    public int MaxOutputObjects { get; init; }

    public long MaxPointCount { get; init; }

    public long MaxPreparationDurationSeconds { get; init; }

    public long MaxJobDurationSeconds { get; init; }

    public int MaxRunningJobs { get; init; }

    public int MaxAdmittedJobs { get; init; }

    public long MaxAdmittedBytes { get; init; }

    public int MaxDeploymentJobs { get; init; }

    public long MaxDeploymentInFlightBytes { get; init; }

    public long? MaxStoredBytes { get; init; }
}

public sealed record SceneInFlightUsage(long Jobs, long SourceBytes, long OutputBytes);

public sealed record SceneStorageUsage
{
    public long StoredBytes { get; init; }

    public required SceneStorageTotal Active { get; init; }

    public required SceneStorageTotal Superseded { get; init; }

    public required SceneStorageTotal Abandoned { get; init; }

    public required SceneStorageTotal Reclaimed { get; init; }
}

public sealed record SceneStorageTotal(long Jobs, long Bytes);
