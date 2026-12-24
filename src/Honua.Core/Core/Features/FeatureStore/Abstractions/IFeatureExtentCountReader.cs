// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

[RequiresPublishedLayerScope]
public interface IFeatureExtentCountReader
{
    // Return the same filtered extent and exact count as GetExtentAsync and CountAsync.
    // Return null for unsupported queries so callers can run the two operations separately.
    Task<(FeatureExtent? Extent, long Count)?> TryGetExtentAndCountAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default);
}
