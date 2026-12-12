// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

/// <summary>Layer-bound reader for drawing geometry with no attribute-dependent styling.</summary>
public interface IRasterGeometryReader
{
    /// <summary>Streams ordered draw batches with validated feature IDs and empty attribute dictionaries.</summary>
    IAsyncEnumerable<ImmutableArray<Feature>> StreamRasterGeometryBatchesAsync(
        FeatureQuery query,
        int batchSize,
        CancellationToken cancellationToken = default);
}
