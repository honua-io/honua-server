// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Abstractions;

// Deployment-wide totals are derived from one row per job attempt and the scene registry, never from
// counters, so a replayed call, a crash or a failover cannot count the same work twice.
public interface ISceneJobLedger
{
    // Returns the limit that refuses the job, or null once its capacity is held. Repeating the call for
    // an open job replaces its reservation and renews its lease.
    Task<SceneLimitDiagnostic?> ReserveCapacityAsync(
        SceneJobReservation reservation,
        SceneLedgerLimits limits,
        CancellationToken cancellationToken);

    Task<SceneLimitDiagnostic?> ReserveOutputAsync(
        SceneOutputReservation reservation,
        SceneLedgerLimits limits,
        CancellationToken cancellationToken);

    // Only the first closure of a job is recorded.
    Task CloseAsync(SceneJobClosure closure, CancellationToken cancellationToken);

    Task<SceneUsage> ReadUsageAsync(CancellationToken cancellationToken);

    // Claims the output of a job that did not publish so it can be deleted; false while an active scene
    // serves it. Once claimed, no scene can name that storage again.
    Task<bool> TryClaimRolledBackOutputAsync(Guid jobId, CancellationToken cancellationToken);

    // Stored output that no scene has served for at least the grace period, or that was claimed but not
    // yet deleted, oldest first.
    Task<IReadOnlyList<SceneStoredOutput>> ListReclaimableOutputAsync(
        TimeSpan grace,
        int maxRows,
        CancellationToken cancellationToken);

    // Claims listed output so it can be deleted; false when a scene serves it again.
    Task<bool> TryClaimUnservedOutputAsync(Guid jobId, TimeSpan grace, CancellationToken cancellationToken);

    Task MarkReclaimedAsync(Guid jobId, CancellationToken cancellationToken);
}
