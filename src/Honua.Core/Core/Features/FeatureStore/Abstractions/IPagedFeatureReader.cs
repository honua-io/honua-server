// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

[RequiresPublishedLayerScope]
public interface IPagedFeatureReader
{
    // Opt in only when the page carries the same authorized fields, geometry and state as GetAsync.
    bool ReturnsStorageSnapshots(FeatureQuery query) => false;

    // Opt in when QueryAsync can serve this first page and its exact authorized total together.
    bool PrefersExactFirstPage(FeatureQuery query) => false;

    Task<PagedQueryResult<Feature>> QueryPageAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default);
}
