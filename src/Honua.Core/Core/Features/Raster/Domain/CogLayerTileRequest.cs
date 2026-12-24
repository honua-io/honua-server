// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Tiles;

namespace Honua.Core.Features.Raster.Domain;

public sealed record CogLayerTileRequest
{
    public required int LayerId { get; init; }

    public string TileMatrixSetId { get; init; } = TileMatrixSetRegistry.WebMercatorQuadId;

    public required int Level { get; init; }

    public required int Row { get; init; }

    public required int Col { get; init; }

    public required RasterFormat Format { get; init; }
}
