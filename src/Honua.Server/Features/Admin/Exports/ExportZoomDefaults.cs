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
// pyramid still fits maxTiles, up to zoom 14, past which vector-tile clients overzoom. When only one
// level fits, the range steps up a level so it keeps two, unless the budget cannot hold even that.
internal static class ExportZoomDefaults
{
    internal const int DetailCeiling = 14;
    private const int OverviewTiles = 4;

    public static ExportZoomRange Choose(ExportZoomInputs inputs)
    {
        var highest = HighestZoom(inputs);
        var overviewTiles = Math.Min(OverviewTiles, inputs.MaxTiles);
        var minZoom = inputs.Zooms.Lowest;
        while (minZoom < highest && TileCount(inputs.Bounds, minZoom + 1) <= overviewTiles)
        {
            minZoom++;
        }

        var maxZoom = DeepestFittingZoom(inputs, minZoom, highest);
        if (maxZoom == minZoom && minZoom > inputs.Zooms.Lowest
            && TileCount(inputs.Bounds, minZoom - 1) + TileCount(inputs.Bounds, minZoom) <= inputs.MaxTiles)
        {
            minZoom--;
        }

        return new ExportZoomRange(minZoom, maxZoom);
    }

    public static (int? MinZoom, int? MaxZoom) Complete(int? minZoom, int? maxZoom, ExportZoomInputs inputs)
    {
        if (minZoom is not null && maxZoom is not null)
        {
            return (minZoom, maxZoom);
        }

        if (minZoom is { } requestedMin)
        {
            return (requestedMin, DeepestFittingZoom(inputs, requestedMin, Math.Max(requestedMin, HighestZoom(inputs))));
        }

        var chosen = Choose(inputs);
        return maxZoom is { } requestedMax
            ? (Math.Min(chosen.MinZoom, requestedMax), requestedMax)
            : (chosen.MinZoom, chosen.MaxZoom);
    }

    private static int HighestZoom(ExportZoomInputs inputs)
        => Math.Max(inputs.Zooms.Lowest, Math.Min(inputs.Zooms.Highest, DetailCeiling));

    internal static long TileCount(double[] bounds, int zoom)
        => TileOperationExecutionCore.TileSpanAt(bounds, zoom).Count;

    private static int DeepestFittingZoom(ExportZoomInputs inputs, int minZoom, int highest)
    {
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

        return maxZoom;
    }
}
