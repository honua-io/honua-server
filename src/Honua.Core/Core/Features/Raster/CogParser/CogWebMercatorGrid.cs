// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Raster.CogParser;

// Direct serving hands out stored COG tiles unchanged, so the full-resolution tiles must coincide
// with WebMercatorQuad tiles at one zoom: square pixels whose tile span divides the world width by
// a power of two, and an origin on that zoom's tile boundaries.
internal static class CogWebMercatorGrid
{
    private const double WorldWidth = 2 * SpatialConstants.WebMercatorExtent;
    private const double PixelTolerance = 1e-3;
    private const int MaxZoom = 30;

    public static bool IsKnown(CogMetadata metadata)
        => metadata.Extent.XMax > metadata.Extent.XMin
           && metadata.Extent.YMax > metadata.Extent.YMin
           && metadata.OverviewLevels.Length > 0
           && metadata.TileWidth > 0
           && metadata.TileHeight > 0;

    public static bool IsAligned(CogMetadata metadata)
    {
        var fullResolution = metadata.OverviewLevels.MaxBy(level => level.Width)!;
        var pixelWidth = (metadata.Extent.XMax - metadata.Extent.XMin) / fullResolution.Width;
        var pixelHeight = (metadata.Extent.YMax - metadata.Extent.YMin) / fullResolution.Height;
        if (Math.Abs(pixelWidth - pixelHeight) * fullResolution.Width > PixelTolerance * pixelWidth)
        {
            return false;
        }

        var zoom = Math.Log2(WorldWidth / (pixelWidth * metadata.TileWidth));
        var roundedZoom = Math.Round(zoom);
        if (roundedZoom is < 0 or > MaxZoom
            || Math.Abs(zoom - roundedZoom) * metadata.TileWidth > PixelTolerance)
        {
            return false;
        }

        var originColumn = (metadata.Extent.XMin + SpatialConstants.WebMercatorExtent) / pixelWidth;
        var originRow = (SpatialConstants.WebMercatorExtent - metadata.Extent.YMax) / pixelHeight;
        return IsOnTileBoundary(originColumn, metadata.TileWidth) && IsOnTileBoundary(originRow, metadata.TileHeight);
    }

    private static bool IsOnTileBoundary(double pixelOffset, int tileSize)
    {
        var tiles = pixelOffset / tileSize;
        return double.IsFinite(tiles) && Math.Abs(tiles - Math.Round(tiles)) * tileSize <= PixelTolerance;
    }
}
