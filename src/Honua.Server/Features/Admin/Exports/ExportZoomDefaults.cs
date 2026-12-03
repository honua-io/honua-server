// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Features.Admin.TileOperations;

namespace Honua.Server.Features.Admin.Exports;

internal readonly record struct ExportZoomRange(int MinZoom, int MaxZoom);

internal sealed record ExportZoomInputs
{
    public required double[] Bounds { get; init; }
    public required int MaxTiles { get; init; }
    public required ExportZoomBounds Zooms { get; init; }
}

// An Export request may omit its zooms. The range then comes from the captured extent: the lowest
// zoom shows the whole layer in at most four tiles, and the highest is the deepest level whose
// pyramid still fits maxTiles, up to zoom 14, past which vector-tile clients overzoom.
internal static class ExportZoomDefaults
{
    internal const int DetailCeiling = 14;
    private const int OverviewTiles = 4;

    public static ExportZoomRange Choose(ExportZoomInputs inputs)
    {
        var highest = Math.Max(inputs.Zooms.Lowest, Math.Min(inputs.Zooms.Highest, DetailCeiling));
        var minZoom = inputs.Zooms.Lowest;
        while (minZoom < highest && TileCount(inputs.Bounds, minZoom + 1) <= OverviewTiles)
        {
            minZoom++;
        }

        var maxZoom = minZoom;
        var pyramidTiles = TileCount(inputs.Bounds, minZoom);
        while (maxZoom < highest)
        {
            pyramidTiles += TileCount(inputs.Bounds, maxZoom + 1);
            if (pyramidTiles > inputs.MaxTiles)
            {
                break;
            }

            maxZoom++;
        }

        return new ExportZoomRange(minZoom, Math.Max(maxZoom, Math.Min(minZoom + 1, highest)));
    }

    public static (int? MinZoom, int? MaxZoom) Complete(int? minZoom, int? maxZoom, ExportZoomInputs inputs)
    {
        if (minZoom is not null && maxZoom is not null)
        {
            return (minZoom, maxZoom);
        }

        var chosen = Choose(inputs);
        var min = minZoom ?? Math.Min(chosen.MinZoom, maxZoom ?? chosen.MinZoom);
        return (min, maxZoom ?? Math.Max(chosen.MaxZoom, min));
    }

    internal static long TileCount(double[] bounds, int zoom)
    {
        var n = 1 << zoom;
        var columns = TileOperationExecutionCore.LonToTileX(Math.Max(bounds[0], bounds[2]), zoom, n)
            - TileOperationExecutionCore.LonToTileX(Math.Min(bounds[0], bounds[2]), zoom, n) + 1L;
        var rows = TileOperationExecutionCore.LatToTileY(Math.Min(bounds[1], bounds[3]), zoom, n)
            - TileOperationExecutionCore.LatToTileY(Math.Max(bounds[1], bounds[3]), zoom, n) + 1L;
        return columns * rows;
    }
}
