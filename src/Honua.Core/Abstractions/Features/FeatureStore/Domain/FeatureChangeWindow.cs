// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Domain;

// A page of changes in (SinceGeneration, ThroughGeneration], oldest first, at most Limit long.
public sealed record FeatureChangeWindow
{
    public required long SinceGeneration { get; init; }

    public required long ThroughGeneration { get; init; }

    public required int[] LayerIds { get; init; }

    public required int Limit { get; init; }

    // Read individual DEFAULT-branch journal entries in generation order, including all deletions.
    public bool PreserveIndividualChanges { get; init; }

    // Optional keyset cursor (generation, objectid) for deterministic store-level paging
    // within (SinceGeneration, ThroughGeneration]. When set, rows at or before the cursor
    // are excluded and results are ordered by (generation, objectid).
    public long? AfterGeneration { get; init; }

    public long? AfterObjectId { get; init; }
}
