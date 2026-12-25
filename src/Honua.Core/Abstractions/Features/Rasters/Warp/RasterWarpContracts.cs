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

public sealed record RasterBlock
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required IReadOnlyList<double[]> Bands { get; init; }
    public required byte[] Mask { get; init; }
    public required RasterSampleType SourceSampleType { get; init; }
    public required IReadOnlyList<string?> BandNames { get; init; }
    public double? NoData { get; init; }
}

public sealed record RasterWindowTileTarget
{
    public required string TileMatrixSetId { get; init; }
    public required int TileMatrix { get; init; }
    public required int TileRow { get; init; }
    public required int TileCol { get; init; }
}

public sealed record RasterWindowRequest
{
    public required RasterWindowTileTarget Target { get; init; }
    public required int TileSize { get; init; }
    public IReadOnlyList<int>? BandIndexes { get; init; }
    public required RasterResampling Resampling { get; init; }
    public double? NoDataOverride { get; init; }

    // A pixel is normally valid when any band has data there; a calculation over the bands needs all of them.
    public bool RequireEveryBand { get; init; }
    public int BufferPixels { get; init; }
    public IReadOnlyDictionary<string, string>? Dimensions { get; init; }
}
