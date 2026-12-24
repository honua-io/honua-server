// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

// Layer-bound. The feature ID is validated, but the attribute dictionary is empty.
[RequiresPublishedLayerScope]
public interface IRasterGeometryReader
{
    IAsyncEnumerable<ImmutableArray<Feature>> StreamRasterGeometryBatchesAsync(
        FeatureQuery query,
        int batchSize,
        CancellationToken cancellationToken = default);
}
