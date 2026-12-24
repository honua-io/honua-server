// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

// Optional reader capability that counts rows matching a top-features query without materializing features.
public interface ITopFeaturesCountReader
{
    // Counts the features selected by FeatureQuery.TopFilter using provider-side aggregation.
    [RequiresPublishedLayerScope]
    Task<long> CountTopFeaturesAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default);
}
