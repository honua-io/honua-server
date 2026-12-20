// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Caching.Memory;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed class CogControlGridTransformer
{
    private const int GridDimension = 17;
    private const int GridPointCount = GridDimension * GridDimension;
    private const int MidpointCellCount = (GridDimension - 1) * (GridDimension - 1);
    private const int MaxSubdivisionLevel = 2;
    private const double ApproximationThresholdPixels = 0.125;
    private const double WebMercatorRadius = 6_378_137.0;
    private const double WebMercatorLimit = 20_037_508.342789244;
    private static readonly TimeSpan CacheSlidingExpiration = TimeSpan.FromMinutes(10);

    private readonly ICoordinateTransformService? _transformService;
    private readonly IMemoryCache _cache;

    public CogControlGridTransformer(ICoordinateTransformService? transformService, IMemoryCache cache)
    {
        _transformService = transformService;
        _cache = cache;
    }

    public async ValueTask<CogControlGrid?> BuildGridAsync(
        CogControlGridRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cacheKey = BuildCacheKey(request);
        if (_cache.TryGetValue(cacheKey, out CogControlGrid? cached) && cached is not null)
        {
            return cached;
        }

        var root = new CogControlBounds
        {
            MinX = request.Bounds.XMin,
            MinY = request.Bounds.YMin,
            MaxX = request.Bounds.XMax,
            MaxY = request.Bounds.YMax,
        };
        var cells = await BuildCellsAsync(request, [root], cancellationToken).ConfigureAwait(false);
        if (cells is null)
        {
            return null;
        }

        var grid = new CogControlGrid { RootBounds = root, Cells = cells };
        _cache.Set(cacheKey, grid, new MemoryCacheEntryOptions { SlidingExpiration = CacheSlidingExpiration, Size = 1 });
        return grid;
    }

    private async ValueTask<IReadOnlyList<CogControlGridCell>?> BuildCellsAsync(
        CogControlGridRequest request,
        IReadOnlyList<CogControlBounds> initialBounds,
        CancellationToken cancellationToken)
    {
        var pending = initialBounds.ToList();
        var accepted = new List<CogControlGridCell>();
        for (var level = 0; level <= MaxSubdivisionLevel; level++)
        {
            var batch = BuildBatchPoints(pending);
            if (!await TransformBatchAsync(batch, request, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var nextPending = new List<CogControlBounds>();
            for (var i = 0; i < pending.Count; i++)
            {
                var cell = SliceCell(pending[i], batch, i);
                if (level == MaxSubdivisionLevel || !ExceedsThreshold(cell, request))
                {
                    accepted.Add(cell);
                }
                else
                {
                    nextPending.AddRange(Subdivide(pending[i]));
                }
            }

            if (nextPending.Count == 0)
            {
                return accepted;
            }

            pending = nextPending;
        }

        return accepted;
    }

    private async ValueTask<bool> TransformBatchAsync(
        (double[] Xs, double[] Ys) batch,
        CogControlGridRequest request,
        CancellationToken cancellationToken)
    {
        if (request.OutputSrid == request.SourceSrid)
        {
            return true;
        }

        if (request.OutputSrid == 3857 && request.SourceSrid == 4326)
        {
            WebMercatorToWgs84(batch.Xs, batch.Ys);
            return true;
        }

        if (request.OutputSrid == 4326 && request.SourceSrid == 3857)
        {
            Wgs84ToWebMercator(batch.Xs, batch.Ys);
            return true;
        }

        if (_transformService is null)
        {
            return false;
        }

        return await _transformService
            .TransformPointsAsync(batch.Xs, batch.Ys, request.OutputSrid, request.SourceSrid, cancellationToken)
            .ConfigureAwait(false);
    }

    private static (double[] Xs, double[] Ys) BuildBatchPoints(List<CogControlBounds> boundsList)
    {
        var stride = GridPointCount + MidpointCellCount;
        var xs = new double[boundsList.Count * stride];
        var ys = new double[boundsList.Count * stride];
        for (var i = 0; i < boundsList.Count; i++)
        {
            PopulateCellPoints(boundsList[i], (xs, ys), i * stride);
        }

        return (xs, ys);
    }

    private static void PopulateCellPoints(CogControlBounds bounds, (double[] Xs, double[] Ys) target, int offset)
    {
        var dx = (bounds.MaxX - bounds.MinX) / (GridDimension - 1);
        var dy = (bounds.MaxY - bounds.MinY) / (GridDimension - 1);
        var cursor = offset;
        for (var gy = 0; gy < GridDimension; gy++)
        {
            var y = bounds.MaxY - (gy * dy);
            for (var gx = 0; gx < GridDimension; gx++)
            {
                target.Xs[cursor] = bounds.MinX + (gx * dx);
                target.Ys[cursor] = y;
                cursor++;
            }
        }

        for (var cy = 0; cy < GridDimension - 1; cy++)
        {
            var y = bounds.MaxY - ((cy + 0.5) * dy);
            for (var cx = 0; cx < GridDimension - 1; cx++)
            {
                target.Xs[cursor] = bounds.MinX + ((cx + 0.5) * dx);
                target.Ys[cursor] = y;
                cursor++;
            }
        }
    }

    private static CogControlGridCell SliceCell(
        CogControlBounds bounds,
        (double[] Xs, double[] Ys) batch,
        int cellIndex)
    {
        var stride = GridPointCount + MidpointCellCount;
        var start = cellIndex * stride;
        var gridX = batch.Xs.AsSpan(start, GridPointCount).ToArray();
        var gridY = batch.Ys.AsSpan(start, GridPointCount).ToArray();
        var midX = batch.Xs.AsSpan(start + GridPointCount, MidpointCellCount).ToArray();
        var midY = batch.Ys.AsSpan(start + GridPointCount, MidpointCellCount).ToArray();
        return new CogControlGridCell { Bounds = bounds, GridX = gridX, GridY = gridY, MidX = midX, MidY = midY };
    }

    private static bool ExceedsThreshold(CogControlGridCell cell, CogControlGridRequest request)
    {
        var thresholdX = ApproximationThresholdPixels * Math.Abs(request.SourcePixelSizeX);
        var thresholdY = ApproximationThresholdPixels * Math.Abs(request.SourcePixelSizeY);
        var idx = 0;
        for (var cy = 0; cy < GridDimension - 1; cy++)
        {
            for (var cx = 0; cx < GridDimension - 1; cx++)
            {
                var i00 = (cy * GridDimension) + cx;
                var i10 = i00 + 1;
                var i01 = i00 + GridDimension;
                var i11 = i01 + 1;
                var interpX = 0.25 * (cell.GridX[i00] + cell.GridX[i10] + cell.GridX[i01] + cell.GridX[i11]);
                var interpY = 0.25 * (cell.GridY[i00] + cell.GridY[i10] + cell.GridY[i01] + cell.GridY[i11]);
                if (Math.Abs(interpX - cell.MidX[idx]) > thresholdX || Math.Abs(interpY - cell.MidY[idx]) > thresholdY)
                {
                    return true;
                }

                idx++;
            }
        }

        return false;
    }

    private static CogControlBounds[] Subdivide(CogControlBounds bounds)
    {
        var midX = 0.5 * (bounds.MinX + bounds.MaxX);
        var midY = 0.5 * (bounds.MinY + bounds.MaxY);
        return
        [
            new() { MinX = bounds.MinX, MinY = midY, MaxX = midX, MaxY = bounds.MaxY },
            new() { MinX = midX, MinY = midY, MaxX = bounds.MaxX, MaxY = bounds.MaxY },
            new() { MinX = bounds.MinX, MinY = bounds.MinY, MaxX = midX, MaxY = midY },
            new() { MinX = midX, MinY = bounds.MinY, MaxX = bounds.MaxX, MaxY = midY },
        ];
    }

    private static void WebMercatorToWgs84(double[] xs, double[] ys)
    {
        for (var i = 0; i < xs.Length; i++)
        {
            xs[i] = (xs[i] / WebMercatorRadius) * (180.0 / Math.PI);
            ys[i] = (2.0 * Math.Atan(Math.Exp(ys[i] / WebMercatorRadius)) - (Math.PI / 2.0)) * (180.0 / Math.PI);
        }
    }

    private static void Wgs84ToWebMercator(double[] xs, double[] ys)
    {
        for (var i = 0; i < xs.Length; i++)
        {
            var lat = Math.Clamp(ys[i], -85.05112878, 85.05112878) * (Math.PI / 180.0);
            xs[i] = Math.Clamp(xs[i] * (Math.PI / 180.0) * WebMercatorRadius, -WebMercatorLimit, WebMercatorLimit);
            ys[i] = WebMercatorRadius * Math.Log(Math.Tan((Math.PI / 4.0) + (lat / 2.0)));
        }
    }

    private static string BuildCacheKey(CogControlGridRequest request)
        => $"cog:warp-grid:{request.TileMatrixSetId}:{request.TileMatrix}:{request.TileRow}:{request.TileCol}:{request.OutputSize}:{request.BufferPixels}:{request.SourceSrid}:{request.SourcePixelSizeX:R}:{request.SourcePixelSizeY:R}";
}

internal sealed record CogControlBounds
{
    public required double MinX { get; init; }
    public required double MinY { get; init; }
    public required double MaxX { get; init; }
    public required double MaxY { get; init; }

    public bool Contains(double x, double y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
}

internal sealed record CogControlGridCell
{
    public required CogControlBounds Bounds { get; init; }
    public required double[] GridX { get; init; }
    public required double[] GridY { get; init; }
    public required double[] MidX { get; init; }
    public required double[] MidY { get; init; }

    public (double X, double Y) Interpolate(double x, double y)
    {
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
}

internal sealed record CogControlGrid
{
    public required CogControlBounds RootBounds { get; init; }
    public required IReadOnlyList<CogControlGridCell> Cells { get; init; }

    public (double X, double Y) Sample(double x, double y)
    {
        foreach (var cell in Cells)
        {
            if (cell.Bounds.Contains(x, y))
            {
                return cell.Interpolate(x, y);
            }
        }

        return Cells[0].Interpolate(x, y);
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
    public required int OutputSrid { get; init; }
    public required int SourceSrid { get; init; }
    public required double SourcePixelSizeX { get; init; }
    public required double SourcePixelSizeY { get; init; }
}
