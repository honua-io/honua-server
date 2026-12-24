// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

// An optional alternative to separate CountAsync and StreamFeaturesAsync calls on
// the same reader. Return null before taking ownership of an unsupported request.
public interface ICountedFeatureStreamReader
{
    // Only opt in when the authorized CountAsync result alone can establish an
    // empty page without skipping any validation normally performed by QueryAsync.
    bool CanResolveEmptyPageFromCount(FeatureQuery query) => false;

    // Independently of preflight support, can a zero from QueryAsync on an empty
    // offset page be trusted as an authorized match count, even after deletes?
    bool ReturnsExactEmptyPageTotal(FeatureQuery query) => false;

    [RequiresPublishedLayerScope]
    ValueTask<ICountedFeaturePage?> TryOpenCountedPageAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default);
}

public interface ICountedFeaturePage : IAsyncDisposable
{
    // Exact at the time of the count. Derive the next link from the probe even
    // if concurrent updates changed the page between the two reads.
    long TotalCount { get; }

    // Single use. Yields at most the requested limit plus one row.
    IAsyncEnumerable<Feature> StreamWithProbeAsync(CancellationToken cancellationToken = default);
}

// A small result can be buffered on the same lease instead of running a second
// count. Either read consumes the page. The buffered result reconciles writes
// made since the count and carries the exact total for the returned rows.
public interface IBufferedCountedFeaturePage : ICountedFeaturePage
{
    ValueTask<QueryResult<Feature>> ReadBufferedAsync(CancellationToken cancellationToken = default);
}
