// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Caching.Memory;

namespace Honua.Server.Features.Protocols.Cog;

// The shared memory cache has no size limit, so control grids live in their own bounded cache.
internal sealed class CogControlGridCache : IDisposable
{
    private const int MaxCells = 10_000;

    public MemoryCache Entries { get; } = new(new MemoryCacheOptions { SizeLimit = MaxCells });

    public void Dispose() => Entries.Dispose();
}

internal sealed record CogControlGridResult
{
    public static CogControlGridResult Outside { get; } = new();

    public CogControlGrid? Grid { get; init; }

    public CogTileFailure? Failure { get; init; }

    public static CogControlGridResult Failed(CogTileFailure failure) => new() { Failure = failure };
}

internal sealed record CogControlBounds
{
    public required double MinX { get; init; }
    public required double MinY { get; init; }
    public required double MaxX { get; init; }
    public required double MaxY { get; init; }

    public static CogControlBounds From(TileBounds bounds)
        => new() { MinX = bounds.XMin, MinY = bounds.YMin, MaxX = bounds.XMax, MaxY = bounds.YMax };

    public static CogControlBounds? Enclosing(ReadOnlySpan<double> xs, ReadOnlySpan<double> ys)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var i = 0; i < xs.Length; i++)
        {
            if (double.IsFinite(xs[i]) && double.IsFinite(ys[i]))
            {
                minX = Math.Min(minX, xs[i]);
                minY = Math.Min(minY, ys[i]);
                maxX = Math.Max(maxX, xs[i]);
                maxY = Math.Max(maxY, ys[i]);
            }
        }

        return minX <= maxX ? new() { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY } : null;
    }

    public CogControlBounds Pad(double fraction)
    {
        var padX = (MaxX - MinX) * fraction;
        var padY = (MaxY - MinY) * fraction;
        return new() { MinX = MinX - padX, MinY = MinY - padY, MaxX = MaxX + padX, MaxY = MaxY + padY };
    }

    public CogControlBounds? Intersect(CogControlBounds other)
    {
        var overlap = new CogControlBounds
        {
            MinX = Math.Max(MinX, other.MinX),
            MinY = Math.Max(MinY, other.MinY),
            MaxX = Math.Min(MaxX, other.MaxX),
            MaxY = Math.Min(MaxY, other.MaxY),
        };
        return overlap.MaxX > overlap.MinX && overlap.MaxY > overlap.MinY ? overlap : null;
    }

    public bool Contains(double x, double y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
}

internal sealed record CogControlGridCell
{
    public required CogControlBounds Bounds { get; init; }
    public required double[] GridX { get; init; }
    public required double[] GridY { get; init; }

    public (double X, double Y) Interpolate(double x, double y)
    {
        if (!(Bounds.MaxX > Bounds.MinX)
            || !(Bounds.MaxY > Bounds.MinY)
            || !double.IsFinite(x)
            || !double.IsFinite(y))
        {
            return (double.NaN, double.NaN);
        }

        const int max = 16;
        var u = Math.Clamp((x - Bounds.MinX) / (Bounds.MaxX - Bounds.MinX), 0.0, 1.0) * max;
        var v = Math.Clamp((Bounds.MaxY - y) / (Bounds.MaxY - Bounds.MinY), 0.0, 1.0) * max;
        var x0 = Math.Min((int)Math.Floor(u), max - 1);
        var y0 = Math.Min((int)Math.Floor(v), max - 1);
        var fx = u - x0;
        var fy = v - y0;
        var i00 = (y0 * 17) + x0;
        var i10 = i00 + 1;
        var i01 = i00 + 17;
        var i11 = i01 + 1;
        var topX = GridX[i00] + ((GridX[i10] - GridX[i00]) * fx);
        var botX = GridX[i01] + ((GridX[i11] - GridX[i01]) * fx);
        var topY = GridY[i00] + ((GridY[i10] - GridY[i00]) * fx);
        var botY = GridY[i01] + ((GridY[i11] - GridY[i01]) * fx);
        return (topX + ((botX - topX) * fy), topY + ((botY - topY) * fy));
    }

    public double ResolutionAtCenter(double outputPixelSizeX, double outputPixelSizeY)
    {
        var centerX = 0.5 * (Bounds.MinX + Bounds.MaxX);
        var centerY = 0.5 * (Bounds.MinY + Bounds.MaxY);
        var stepX = Math.Min(outputPixelSizeX, 0.25 * (Bounds.MaxX - Bounds.MinX));
        var stepY = Math.Min(outputPixelSizeY, 0.25 * (Bounds.MaxY - Bounds.MinY));
        if (!(stepX > 0.0) || !(stepY > 0.0) || !double.IsFinite(stepX) || !double.IsFinite(stepY))
        {
            return double.NaN;
        }

        var center = Interpolate(centerX, centerY);
        var right = Interpolate(centerX + stepX, centerY);
        var below = Interpolate(centerX, centerY - stepY);
        var scaleX = outputPixelSizeX / stepX;
        var scaleY = outputPixelSizeY / stepY;
        return RasterWarpPlanner.ComputeOutputResolution(
            new Vector2D((right.X - center.X) * scaleX, (right.Y - center.Y) * scaleX),
            new Vector2D((below.X - center.X) * scaleY, (below.Y - center.Y) * scaleY));
    }
}

internal sealed record CogControlGrid
{
    public required IReadOnlyList<CogControlGridCell> Cells { get; init; }

    // Size of an output pixel in source units; not finite when the middle of the tile has no source position.
    public required double OutputResolution { get; init; }

    public (double X, double Y) Sample(double x, double y)
    {
        foreach (var cell in Cells)
        {
            if (cell.Bounds.Contains(x, y))
            {
                return cell.Interpolate(x, y);
            }
        }

        return (double.NaN, double.NaN);
    }
}

internal sealed record CogControlGridRequest
{
    public required string TileMatrixSetId { get; init; }
    public required int TileMatrix { get; init; }
    public required int TileRow { get; init; }
    public required int TileCol { get; init; }
    public required int OutputSize { get; init; }
    public int BufferPixels { get; init; }
    public required TileBounds Bounds { get; init; }
    public required double OutputPixelSizeX { get; init; }
    public required double OutputPixelSizeY { get; init; }
    public required int OutputSrid { get; init; }
    public required int SourceSrid { get; init; }
    public required RasterExtent SourceExtent { get; init; }
    public required double SourcePixelSizeX { get; init; }
    public required double SourcePixelSizeY { get; init; }
}
