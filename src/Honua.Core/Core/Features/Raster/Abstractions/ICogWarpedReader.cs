// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.Abstractions;

public interface ICogWarpedReader
{
    ValueTask<RasterBlock?> ReadTileAsync(
        CogRegistration registration,
        RasterWindowRequest request,
        CancellationToken cancellationToken);
}
