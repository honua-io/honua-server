// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Caching.Memory;

namespace Honua.Server.Features.Protocols.Cog;

// Maps output pixels to source coordinates through a sparse grid of exactly transformed points. The
// grid covers only the part of the tile the source can reach, so a projection is never evaluated
// far outside the area it is defined for.
internal sealed class CogControlGridTransformer : ICogFootprintTransformer
{
    internal const string TransformUnavailableMessage =
        "The source coordinate reference system cannot be transformed to the tile matrix set's coordinate reference system.";
    internal const string DistortionBudgetMessage =
        "The source projection is too distorted across this tile to reproject it accurately; request a higher zoom.";

    private const int GridDimension = 17;
    private const int GridPointCount = GridDimension * GridDimension;
    private const int MidpointCellCount = (GridDimension - 1) * (GridDimension - 1);
    private const int MaxSubdivisionLevel = 2;
    private const double ApproximationThresholdPixels = 0.125;
    private const double SampledBoundsPadding = 1.0 / (GridDimension - 1);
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

    public async ValueTask<CogControlGridResult> BuildGridAsync(
        CogControlGridRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cacheKey = BuildCacheKey(request);
        if (_cache.TryGetValue(cacheKey, out CogControlGridResult? cached) && cached is not null)
        {
            return cached;
        }

        var reachable = await ResolveReachableBoundsAsync(request, cancellationToken).ConfigureAwait(false);
        if (reachable is null)
        {
            return CogControlGridResult.Outside;
        }

        var result = await BuildCellsAsync(request, reachable, cancellationToken).ConfigureAwait(false);
        if (result.Failure is not { Reason: CogTileFailureReason.CrsTransformUnavailable })
        {
            Cache(cacheKey, result, Math.Max(1, result.Grid?.Cells.Count ?? 0));
        }

        return result;
    }

    // Null when the tile and the source do not overlap. When the source outline itself has no image in the
    // output system (a pole in Web Mercator), the whole tile is mapped.
    private async ValueTask<CogControlBounds?> ResolveReachableBoundsAsync(
        CogControlGridRequest request,
        CancellationToken cancellationToken)
    {
        var tile = CogControlBounds.From(request.Bounds);
        var source = await ResolveOutlineAsync(request.SourceExtent, (request.SourceSrid, request.OutputSrid), cancellationToken).ConfigureAwait(false);
        return source is null ? tile : tile.Intersect(source);
    }

    public async ValueTask<RasterExtent?> TransformFootprintAsync(RasterExtent extent, int targetSrid, CancellationToken cancellationToken)
        => await ResolveOutlineAsync(extent, (extent.Srid ?? 0, targetSrid), cancellationToken).ConfigureAwait(false) is { } outline
            ? new RasterExtent { XMin = outline.MinX, YMin = outline.MinY, XMax = outline.MaxX, YMax = outline.MaxY, Srid = targetSrid }
            : null;

    private async ValueTask<CogControlBounds?> ResolveOutlineAsync(
        RasterExtent extent,
        (int From, int To) srids,
        CancellationToken cancellationToken)
    {
        var cacheKey = FormattableString.Invariant(
            $"cog:warp-outline:{srids.From}:{srids.To}:{extent.XMin:R}:{extent.YMin:R}:{extent.XMax:R}:{extent.YMax:R}");
        if (_cache.TryGetValue(cacheKey, out CogControlBounds? cached) && cached is not null)
        {
            return cached;
        }

        var batch = BuildBatchPoints([new() { MinX = extent.XMin, MinY = extent.YMin, MaxX = extent.XMax, MaxY = extent.YMax }]);
        if (!await TransformBatchAsync(batch, srids, cancellationToken).ConfigureAwait(false)
            || CogControlBounds.Enclosing(batch.Xs, batch.Ys) is not { } outline)
        {
            return null;
        }

        var padded = outline.Pad(SampledBoundsPadding);
        Cache(cacheKey, padded, 1);
        return padded;
    }

    private async ValueTask<CogControlGridResult> BuildCellsAsync(
        CogControlGridRequest request,
        CogControlBounds root,
        CancellationToken cancellationToken)
    {
        var pending = new List<CogControlBounds> { root };
        var accepted = new List<CogControlGridCell>();
        double? outputResolution = null;
        for (var level = 0; level <= MaxSubdivisionLevel && pending.Count > 0; level++)
        {
            var batch = BuildBatchPoints(pending);
            if (!await TransformBatchAsync(batch, (request.OutputSrid, request.SourceSrid), cancellationToken).ConfigureAwait(false))
            {
                return CogControlGridResult.Failed(new CogTileFailure(CogTileFailureReason.CrsTransformUnavailable, TransformUnavailableMessage));
            }

            outputResolution ??= SliceCell(root, batch, 0).ResolutionAtCenter(request.OutputPixelSizeX, request.OutputPixelSizeY);
            pending = SplitCells((pending, batch), (request.SourceExtent, ResolveTolerance(request, outputResolution.Value)), accepted);
        }

        return pending.Count > 0
            ? CogControlGridResult.Failed(new CogTileFailure(CogTileFailureReason.BudgetExceeded, DistortionBudgetMessage))
            : new CogControlGridResult { Grid = new CogControlGrid { Cells = accepted, OutputResolution = outputResolution!.Value } };
    }

    // Keeps the cells that interpolate accurately, drops those that miss the source and returns the quadrants of the rest.
    private static List<CogControlBounds> SplitCells(
        (List<CogControlBounds> Bounds, (double[] Xs, double[] Ys) Batch) level,
        (RasterExtent SourceExtent, (double X, double Y) Tolerance) limits,
        List<CogControlGridCell> accepted)
    {
        var unresolved = new List<CogControlBounds>();
        for (var i = 0; i < level.Bounds.Count; i++)
        {
            var cell = SliceCell(level.Bounds[i], level.Batch, i);
            if (!ReachesSource(cell, limits.SourceExtent))
            {
                continue;
            }

            if (ExceedsTolerance(cell, MidpointsOf(level.Batch, i), limits.Tolerance))
            {
                unresolved.AddRange(Subdivide(level.Bounds[i]));
            }
            else
            {
                accepted.Add(cell);
            }
        }

        return unresolved;
    }

    private static bool ReachesSource(CogControlGridCell cell, RasterExtent source)
        => CogControlBounds.Enclosing(cell.GridX, cell.GridY) is { } covered
            && covered.Pad(SampledBoundsPadding).Intersect(
                new() { MinX = source.XMin, MinY = source.YMin, MaxX = source.XMax, MaxY = source.YMax }) is not null;

    // An overview at most as fine as the output is read, so an error is visible only relative to the
    // coarser of the output pixel and the full-resolution source pixel.
    private static (double X, double Y) ResolveTolerance(CogControlGridRequest request, double outputResolution)
    {
        var outputPixel = double.IsFinite(outputResolution) ? outputResolution : 0.0;
        return (
            ApproximationThresholdPixels * Math.Max(Math.Abs(request.SourcePixelSizeX), outputPixel),
            ApproximationThresholdPixels * Math.Max(Math.Abs(request.SourcePixelSizeY), outputPixel));
    }

    private void Cache<TEntry>(string key, TEntry entry, int size)
        => _cache.Set(key, entry, new MemoryCacheEntryOptions { SlidingExpiration = CacheSlidingExpiration, Size = size });

    private async ValueTask<bool> TransformBatchAsync(
        (double[] Xs, double[] Ys) batch,
        (int From, int To) srids,
        CancellationToken cancellationToken)
    {
        if (srids.From == srids.To)
        {
            return true;
        }

        if (srids is { From: 3857, To: 4326 })
        {
            WebMercatorToWgs84(batch.Xs, batch.Ys);
            return true;
        }

        if (srids is { From: 4326, To: 3857 })
        {
            Wgs84ToWebMercator(batch.Xs, batch.Ys);
            return true;
        }

        if (_transformService is null)
        {
            return false;
        }

        return await _transformService
            .TransformPointsAsync(batch.Xs, batch.Ys, srids.From, srids.To, cancellationToken)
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
        var start = cellIndex * (GridPointCount + MidpointCellCount);
        return new CogControlGridCell
        {
            Bounds = bounds,
            GridX = batch.Xs.AsSpan(start, GridPointCount).ToArray(),
            GridY = batch.Ys.AsSpan(start, GridPointCount).ToArray(),
        };
    }

    private static (ReadOnlyMemory<double> Xs, ReadOnlyMemory<double> Ys) MidpointsOf((double[] Xs, double[] Ys) batch, int cellIndex)
    {
        var start = (cellIndex * (GridPointCount + MidpointCellCount)) + GridPointCount;
        return (batch.Xs.AsMemory(start, MidpointCellCount), batch.Ys.AsMemory(start, MidpointCellCount));
    }

    private static bool ExceedsTolerance(
        CogControlGridCell cell,
        (ReadOnlyMemory<double> Xs, ReadOnlyMemory<double> Ys) midpoints,
        (double X, double Y) tolerance)
    {
        var exactX = midpoints.Xs.Span;
        var exactY = midpoints.Ys.Span;
        for (var index = 0; index < MidpointCellCount; index++)
        {
            if (SubcellExceedsTolerance(cell, (index, exactX[index], exactY[index]), tolerance))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SubcellExceedsTolerance(
        CogControlGridCell cell,
        (int Index, double ExactX, double ExactY) sample,
        (double X, double Y) tolerance)
    {
        var i00 = ((sample.Index / (GridDimension - 1)) * GridDimension) + (sample.Index % (GridDimension - 1));
        var i01 = i00 + GridDimension;
        var (anyCornerFinite, allCornersFinite) = InspectCornerFiniteness(cell, (i00, i01));
        var midpointFinite = double.IsFinite(sample.ExactX) && double.IsFinite(sample.ExactY);
        if (anyCornerFinite != allCornersFinite || allCornersFinite != midpointFinite)
        {
            return true;
        }

        if (!allCornersFinite)
        {
            return false;
        }

        var interpolatedX = 0.25 * (cell.GridX[i00] + cell.GridX[i00 + 1] + cell.GridX[i01] + cell.GridX[i01 + 1]);
        var interpolatedY = 0.25 * (cell.GridY[i00] + cell.GridY[i00 + 1] + cell.GridY[i01] + cell.GridY[i01 + 1]);
        return Math.Abs(interpolatedX - sample.ExactX) > tolerance.X || Math.Abs(interpolatedY - sample.ExactY) > tolerance.Y;
    }

    private static (bool AnyFinite, bool AllFinite) InspectCornerFiniteness(CogControlGridCell cell, (int I00, int I01) indices)
    {
        var f00 = double.IsFinite(cell.GridX[indices.I00]) && double.IsFinite(cell.GridY[indices.I00]);
        var f10 = double.IsFinite(cell.GridX[indices.I00 + 1]) && double.IsFinite(cell.GridY[indices.I00 + 1]);
        var f01 = double.IsFinite(cell.GridX[indices.I01]) && double.IsFinite(cell.GridY[indices.I01]);
        var f11 = double.IsFinite(cell.GridX[indices.I01 + 1]) && double.IsFinite(cell.GridY[indices.I01 + 1]);
        return (f00 || f10 || f01 || f11, f00 && f10 && f01 && f11);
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
        => FormattableString.Invariant($"cog:warp-grid:{request.TileMatrixSetId}:{request.TileMatrix}:{request.TileRow}:{request.TileCol}:{request.OutputSize}:{request.BufferPixels}:{request.SourceSrid}:")
            + FormattableString.Invariant($"{request.SourcePixelSizeX:R}:{request.SourcePixelSizeY:R}:{request.SourceExtent.XMin:R}:{request.SourceExtent.YMin:R}:{request.SourceExtent.XMax:R}:{request.SourceExtent.YMax:R}");
}
