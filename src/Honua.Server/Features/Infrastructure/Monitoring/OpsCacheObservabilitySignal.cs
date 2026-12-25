// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Infrastructure.Monitoring;

internal interface IOpsCacheObservabilitySignal
{
    OpsCacheObservabilitySnapshot GetSnapshot(DateTimeOffset now);
}

internal sealed record OpsCacheObservabilitySnapshot
{
    public required SharedCacheObservabilitySnapshot Shared { get; init; }

    public required CatalogRevisionLagSnapshot RevisionLag { get; init; }
}

internal sealed record LiveOpsCacheSignalDependencies
{
    public required SharedCacheObservabilityTracker ObservabilityTracker { get; init; }

    public required CatalogRevisionLagTracker RevisionLagTracker { get; init; }

    public CdnPurgeReliability? PurgeReliability { get; init; }
}

internal sealed class LiveOpsCacheObservabilitySignal(LiveOpsCacheSignalDependencies dependencies)
    : IOpsCacheObservabilitySignal
{
    private static readonly TimeSpan LagLookbackWindow = TimeSpan.FromMinutes(15);

    public OpsCacheObservabilitySnapshot GetSnapshot(DateTimeOffset now)
    {
        var reliabilityFailing = dependencies.PurgeReliability?.IsInFailureHoldOff() == true;

        var shared = dependencies.ObservabilityTracker.GetSnapshot(new SharedCacheRuntimeContext
        {
            ReliabilityInFailureHoldOff = reliabilityFailing,
        });
        var revisionLag = dependencies.RevisionLagTracker.GetSnapshot(now, LagLookbackWindow);

        return new OpsCacheObservabilitySnapshot
        {
            Shared = shared,
            RevisionLag = revisionLag,
        };
    }
}
