// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Scene.Domain;

public sealed record SceneJobReservation
{
    public required Guid JobId { get; init; }

    public required Guid DatasetId { get; init; }

    public required SceneSourceKind SourceKind { get; init; }

    public required long SourceBytes { get; init; }

    // The staged upload the job reads, when it has one. Nothing else about the upload is stored with the job.
    public string? SourceReference { get; init; }
}

public sealed record SceneOutputReservation(Guid JobId, long Bytes, int Objects)
{
    public required string AssetRoot { get; init; }

    public string? StoragePrefix { get; init; }
}

public sealed record SceneJobClosure(Guid JobId, SceneJobOutcome Outcome, TimeSpan? RunTime)
{
    // True when none of the reserved output is left in storage.
    public bool OutputReclaimed { get; init; }

    // Set when only part of the reserved output is left in storage.
    public SceneUsageTotal? OutputRemaining { get; init; }
}

public sealed record SceneStoredOutput(Guid JobId, string StoragePrefix);

public sealed record SceneLedgerLimits
{
    public required int MaxJobs { get; init; }

    public required long MaxInFlightBytes { get; init; }

    public long? MaxStoredBytes { get; init; }

    public required TimeSpan MaxJobDuration { get; init; }

    public required TimeSpan JobLease { get; init; }
}

public readonly record struct SceneUsageTotal(long Count, long Bytes);

public sealed record SceneUsage
{
    public SceneUsageTotal InFlightSources { get; init; }

    public long InFlightOutputBytes { get; init; }

    public SceneUsageTotal Active { get; init; }

    public SceneUsageTotal Superseded { get; init; }

    public SceneUsageTotal Abandoned { get; init; }

    public SceneUsageTotal Reclaimed { get; init; }

    public long UnmeteredScenes { get; init; }

    public long StoredBytes => Active.Bytes + Superseded.Bytes + Abandoned.Bytes + InFlightOutputBytes;
}
