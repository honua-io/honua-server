// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed record HistogramReadRequest
{
    public required int LayerId { get; init; }

    public required IReadOnlyList<RasterInfo> Rasters { get; init; }

    public required RasterMergeStrategy MergeStrategy { get; init; }

    public int[]? Bands { get; init; }

    // Runs when the scan outlives the response budget and the histograms come back empty.
    public required Action OnBudgetExceeded { get; init; }
}
