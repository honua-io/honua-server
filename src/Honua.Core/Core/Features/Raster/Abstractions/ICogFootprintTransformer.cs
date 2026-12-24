// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Abstractions;

public interface ICogFootprintTransformer
{
    // The area an extent covers in another projection, slightly enlarged; null when it has no image there.
    ValueTask<RasterExtent?> TransformFootprintAsync(RasterExtent extent, int targetSrid, CancellationToken cancellationToken);
}
