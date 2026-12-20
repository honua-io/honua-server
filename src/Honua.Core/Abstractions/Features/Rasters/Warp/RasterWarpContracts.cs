// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Rasters.Warp;

public enum RasterSampleType
{
    Unsigned8,
    Signed8,
    Unsigned16,
    Signed16,
    Unsigned32,
    Signed32,
    Floating32,
    Floating64,
}

public enum RasterResampling
{
    Nearest,
    Bilinear,
}

public sealed record RasterBlock(
    int Width,
    int Height,
    IReadOnlyList<double[]> Bands,
    byte[] Mask,
    RasterSampleType SourceSampleType,
    IReadOnlyList<string?> BandNames,
    double? NoData);

public sealed record RasterWindowTileTarget(
    string TileMatrixSetId,
    int TileMatrix,
    int TileRow,
    int TileCol);

public sealed record RasterWindowRequest(
    RasterWindowTileTarget Target,
    int TileSize,
    IReadOnlyList<int>? BandIndexes,
    RasterResampling Resampling,
    double? NoDataOverride,
    int BufferPixels = 0,
    IReadOnlyDictionary<string, string>? Dimensions = null);
