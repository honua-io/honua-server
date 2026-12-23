// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.Abstractions;

public interface ICogWarpedReader
{
    ValueTask<WarpedTileReadResult> ReadTileAsync(
        WarpedTileReadRequest request,
        CancellationToken cancellationToken);
}

public sealed record WarpedTileReadRequest
{
    public required CogRegistration Registration { get; init; }

    public required RasterWindowRequest Window { get; init; }

    // Called once the source tiles are known and before any range read.
    public Func<RasterWorkEstimate, CancellationToken, ValueTask<RasterAdmissionDecision?>>? AdmitAsync { get; init; }
}

// Every property is null when the tile lies entirely outside the source.
public sealed record WarpedTileReadResult
{
    public RasterBlock? Block { get; init; }

    public RasterAdmissionDecision? AdmissionDenial { get; init; }

    public CogTileFailure? Failure { get; init; }

    // The file is damaged where the tile lies, which is not the same as having no imagery there.
    public bool ReadFailed { get; init; }
}
