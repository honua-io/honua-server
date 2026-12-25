// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Abstractions;

// Each yielded count includes every source row, even those with no drawable point.
// Nulls and geometries larger than one EWKB Point ZM with SRID (41 bytes)
// can be skipped without invoking either callback.
// The consumer can draw and reset its buffer before requesting the next batch.
[RequiresPublishedLayerScope]
public interface IRasterPointBatchReader : IRasterGeometryReader
{
    // Without an explicit sort, tile batches follow the same primary-key order as paged reads.
    bool SupportsImplicitPrimaryKeyOrder => false;

    IAsyncEnumerable<int> StreamRasterPointBatchesAsync(
        FeatureQuery query,
        RasterPointBatch batch,
        CancellationToken cancellationToken = default);
}

// Both callbacks receive coordinates in the requested output CRS. Only the WKB
// form can contain non-point geometry, and the span is valid for this call only.
public readonly record struct RasterPointBatch(
    int Capacity,
    Action<ReadOnlySpan<byte>> AddGeometry,
    Action<double, double> AddPoint)
{
    // Optional exterior symbols do not count toward the source page or its density.
    public RasterPointMargin? Margin { get; init; }
}

// Width and height are per-side distances in the viewport CRS.
public sealed record RasterPointMargin(double Width, double Height, Action<double, double> AddPoint);
