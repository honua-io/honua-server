// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.Warp;

public readonly record struct ByteRange(long Offset, long Length)
{
    public long End => Offset + Length;
}

public readonly record struct SourcePixelWindow
{
    public required double MinX { get; init; }
    public required double MinY { get; init; }
    public required double MaxX { get; init; }
    public required double MaxY { get; init; }
}

public readonly record struct SourceGridSpec
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int TileWidth { get; init; }
    public required int TileHeight { get; init; }
}

public readonly record struct SourceTileCoord(int Col, int Row);

public readonly record struct Vector2D(double X, double Y);

public sealed record SourceTilePlan
{
    public required IReadOnlyList<SourceTileCoord> Tiles { get; init; }

    // Source pixels the resampler can touch, padded and clipped to the source.
    public SourcePixelWindow Window { get; init; }

    public bool ExceededBudget { get; init; }
    public string? ErrorMessage { get; init; }

    public static SourceTilePlan Empty { get; } = new() { Tiles = [] };

    public static SourceTilePlan BudgetExceeded(string errorMessage)
        => new() { Tiles = [], ExceededBudget = true, ErrorMessage = errorMessage };
}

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
        RasterResampling resampling,
        int maxSourceTiles = DefaultMaxSourceTiles)
        => PlanSourceTilesCore(window, grid, new TilePlanOptions(resampling == RasterResampling.Bilinear ? 1.0 : 0.0, maxSourceTiles));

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
            return SourceTilePlan.Empty;
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxSourceTiles);
        var clipped = ClipWindow(window, grid, options.PadPixels);
        if (clipped.MaxX <= clipped.MinX || clipped.MaxY <= clipped.MinY)
        {
            return SourceTilePlan.Empty;
        }

        var minCol = (int)Math.Floor(clipped.MinX / grid.TileWidth);
        var minRow = (int)Math.Floor(clipped.MinY / grid.TileHeight);
        var maxCol = (int)Math.Ceiling(clipped.MaxX / grid.TileWidth) - 1;
        var maxRow = (int)Math.Ceiling(clipped.MaxY / grid.TileHeight) - 1;
        var total = ((long)maxCol - minCol + 1) * ((long)maxRow - minRow + 1);
        if (total > options.MaxSourceTiles)
        {
            return SourceTilePlan.BudgetExceeded(MissingOverviewMessage);
        }

        var tiles = new List<SourceTileCoord>((int)total);
        for (var row = minRow; row <= maxRow; row++)
        {
            for (var col = minCol; col <= maxCol; col++)
            {
                tiles.Add(new SourceTileCoord(col, row));
            }
        }

        return new SourceTilePlan { Tiles = tiles, Window = clipped };
    }

    private static SourcePixelWindow ClipWindow(SourcePixelWindow window, SourceGridSpec grid, double padPixels)
        => new()
        {
            MinX = Math.Max(0.0, window.MinX - padPixels),
            MinY = Math.Max(0.0, window.MinY - padPixels),
            MaxX = Math.Min(grid.Width, window.MaxX + padPixels),
            MaxY = Math.Min(grid.Height, window.MaxY + padPixels),
        };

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
            if (next.Offset - current.End <= maxGapBytes)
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
