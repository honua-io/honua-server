// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.Warp;

public readonly record struct ByteRange(long Offset, long Length)
{
    public long End => Offset + Length;
}

public readonly record struct SourcePixelWindow(double MinX, double MinY, double MaxX, double MaxY);

public readonly record struct SourceGridSpec(int Width, int Height, int TileWidth, int TileHeight);

public readonly record struct SourceTileCoord(int Col, int Row);

public readonly record struct Vector2D(double X, double Y);

public sealed record SourceTilePlan(
    IReadOnlyList<SourceTileCoord> Tiles,
    bool ExceededBudget,
    string? ErrorMessage);

public static class RasterWarpPlanner
{
    public const long DefaultCoalesceGapBytes = 64 * 1024;
    public const int DefaultMaxSourceTiles = 16;
    public const int MaxBandCount = 16;
    public const int MaxBufferPixels = 2;
    public const string MissingOverviewMessage =
        "Source has no overview at this zoom; build overviews or request a higher zoom.";

    public static string? ValidateRequest(RasterWindowRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TileSize is not (256 or 512))
        {
            return "TileSize must be 256 or 512.";
        }

        if (request.BufferPixels < 0 || request.BufferPixels > MaxBufferPixels)
        {
            return $"BufferPixels must be between 0 and {MaxBufferPixels}.";
        }

        if (request.BandIndexes is not { } bands)
        {
            return null;
        }

        if (bands.Count == 0 || bands.Count > MaxBandCount)
        {
            return $"BandIndexes must contain between 1 and {MaxBandCount} entries.";
        }

        foreach (var band in bands)
        {
            if (band <= 0)
            {
                return "BandIndexes entries must be 1-based positive integers.";
            }
        }

        return null;
    }

    public static double ComputeOutputResolution(Vector2D deltaX, Vector2D deltaY)
    {
        var rx = Math.Sqrt((deltaX.X * deltaX.X) + (deltaX.Y * deltaX.Y));
        var ry = Math.Sqrt((deltaY.X * deltaY.X) + (deltaY.Y * deltaY.Y));
        return Math.Sqrt(rx * ry);
    }

    public static SourceTilePlan PlanSourceTiles(
        SourcePixelWindow window,
        SourceGridSpec grid,
        RasterResampling resampling)
        => PlanSourceTilesCore(window, grid, new TilePlanOptions(resampling == RasterResampling.Bilinear ? 1.0 : 0.0, DefaultMaxSourceTiles));

    public static SourceTilePlan PlanSourceTiles(
        SourcePixelWindow window,
        SourceGridSpec grid,
        int maxSourceTiles)
        => PlanSourceTilesCore(window, grid, new TilePlanOptions(0.0, maxSourceTiles));

    private readonly record struct TilePlanOptions(double PadPixels, int MaxSourceTiles);

    private static SourceTilePlan PlanSourceTilesCore(
        SourcePixelWindow window,
        SourceGridSpec grid,
        TilePlanOptions options)
    {
        if (grid.Width <= 0 || grid.Height <= 0 || grid.TileWidth <= 0 || grid.TileHeight <= 0)
        {
            return new SourceTilePlan([], false, null);
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxSourceTiles);
        var minX = Math.Max(0.0, window.MinX - options.PadPixels);
        var minY = Math.Max(0.0, window.MinY - options.PadPixels);
        var maxX = Math.Min(grid.Width, window.MaxX + options.PadPixels);
        var maxY = Math.Min(grid.Height, window.MaxY + options.PadPixels);
        if (maxX <= minX || maxY <= minY)
        {
            return new SourceTilePlan([], false, null);
        }

        var minCol = (int)Math.Floor(minX / grid.TileWidth);
        var minRow = (int)Math.Floor(minY / grid.TileHeight);
        var maxCol = (int)Math.Floor((maxX - 1e-9) / grid.TileWidth);
        var maxRow = (int)Math.Floor((maxY - 1e-9) / grid.TileHeight);
        var total = ((long)maxCol - minCol + 1) * ((long)maxRow - minRow + 1);
        if (total > options.MaxSourceTiles)
        {
            return new SourceTilePlan([], true, MissingOverviewMessage);
        }

        var tiles = new List<SourceTileCoord>((int)total);
        for (var row = minRow; row <= maxRow; row++)
        {
            for (var col = minCol; col <= maxCol; col++)
            {
                tiles.Add(new SourceTileCoord(col, row));
            }
        }

        return new SourceTilePlan(tiles, false, null);
    }

    public static IReadOnlyList<ByteRange> CoalesceByteRanges(
        IReadOnlyList<ByteRange> ranges,
        long maxGapBytes = DefaultCoalesceGapBytes)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        ArgumentOutOfRangeException.ThrowIfNegative(maxGapBytes);

        var sorted = ranges
            .Where(static range => range.Length > 0 && range.Offset >= 0)
            .OrderBy(static range => range.Offset)
            .ThenBy(static range => range.Length)
            .ToArray();
        if (sorted.Length == 0)
        {
            return [];
        }

        var merged = new List<ByteRange>(sorted.Length);
        var current = sorted[0];
        for (var i = 1; i < sorted.Length; i++)
        {
            var next = sorted[i];
            if (next.Offset <= current.End + maxGapBytes)
            {
                var newEnd = Math.Max(current.End, next.End);
                current = new ByteRange(current.Offset, newEnd - current.Offset);
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }

        merged.Add(current);
        return merged;
    }
}
