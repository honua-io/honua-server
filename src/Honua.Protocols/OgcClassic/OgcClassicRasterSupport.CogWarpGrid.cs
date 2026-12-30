// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicRasterSupport
{
    private const int ProjectedWarpControlGridSize = 33;
    private const int MaxExactProjectedPixels = 512 * 512;
    private const int MaxProjectedMercatorDimension = 4096;
    private const double HalfMercatorWorld = CogWorldSpan / 2d;

    internal sealed class ProjectedWarpGrid
    {
        public required int OutputWidth { get; init; }
        public required int OutputHeight { get; init; }
        public required int Cols { get; init; }
        public required int Rows { get; init; }
        public required double[] ControlX { get; init; }
        public required double[] ControlY { get; init; }
        public required CogMercatorExtent MercatorExtent { get; init; }
        public required int MercatorWidth { get; init; }
        public required int MercatorHeight { get; init; }
    }

    private static bool RequiresProjectedWarp(int requestSrid)
        => !SpatialReferenceExtensions.IsWebMercatorSrid(requestSrid)
            && !GeographicSridClassifier.IsGeographicSrid(requestSrid);

    // Projects a control grid of output pixel centers from the requested projected CRS into
    // Web Mercator so WMS COG maps warp accurately instead of stretching a bounding box.
    private static async Task<ProjectedWarpGrid?> TryBuildProjectedWarpGridAsync(
        HttpContext context,
        RasterMapRenderInput input,
        CancellationToken cancellationToken)
    {
        var transformService = HasValidProjectedExtent(input)
            ? context.RequestServices.GetService<ICoordinateTransformService>()
            : null;
        if (transformService is null)
        {
            return null;
        }

        var gridSize = (Math.Min(input.Width, ProjectedWarpControlGridSize), Math.Min(input.Height, ProjectedWarpControlGridSize));
        var points = await TryTransformControlGridAsync(transformService, (input, gridSize), cancellationToken)
            .ConfigureAwait(false);
        if (points is null)
        {
            return null;
        }

        if (NeedsExactProjectedGrid(points.Value.Xs, gridSize, input))
        {
            gridSize = (input.Width, input.Height);
            points = await TryTransformControlGridAsync(transformService, (input, gridSize), cancellationToken)
                .ConfigureAwait(false);
        }

        return points is { } resolved ? FinalizeProjectedWarpGrid(input, gridSize, resolved) : null;
    }

    private static bool HasValidProjectedExtent(RasterMapRenderInput input)
        => input.Width > 0 && input.Height > 0
            && input.Extent.MaxX > input.Extent.MinX
            && input.Extent.MaxY > input.Extent.MinY;

    private static bool NeedsExactProjectedGrid(double[] xs, (int Cols, int Rows) gridSize, RasterMapRenderInput input)
        => HasMercatorWrapJump(xs, gridSize.Cols, gridSize.Rows)
            && (long)input.Width * input.Height <= MaxExactProjectedPixels;

    private static async Task<(double[] Xs, double[] Ys)?> TryTransformControlGridAsync(
        ICoordinateTransformService transformService,
        (RasterMapRenderInput Input, (int Cols, int Rows) GridSize) request,
        CancellationToken cancellationToken)
    {
        var (xs, ys) = BuildControlGridCoordinates(request.Input, request.GridSize);
        var ok = await transformService
            .TransformPointsAsync(xs, ys, request.Input.RequestSrid, 3857, cancellationToken)
            .ConfigureAwait(false);
        return ok ? (xs, ys) : null;
    }

    private static (double[] Xs, double[] Ys) BuildControlGridCoordinates(
        RasterMapRenderInput input,
        (int Cols, int Rows) gridSize)
    {
        var xs = new double[checked(gridSize.Cols * gridSize.Rows)];
        var ys = new double[xs.Length];
        var spanX = input.Extent.MaxX - input.Extent.MinX;
        var spanY = input.Extent.MaxY - input.Extent.MinY;
        var stepX = gridSize.Cols > 1 ? (double)(input.Width - 1) / (gridSize.Cols - 1) : 0d;
        var stepY = gridSize.Rows > 1 ? (double)(input.Height - 1) / (gridSize.Rows - 1) : 0d;

        for (var r = 0; r < gridSize.Rows; r++)
        {
            var wy = input.Extent.MaxY - ((((r * stepY) + 0.5) / input.Height) * spanY);
            var rowOffset = r * gridSize.Cols;
            for (var c = 0; c < gridSize.Cols; c++)
            {
                xs[rowOffset + c] = input.Extent.MinX + ((((c * stepX) + 0.5) / input.Width) * spanX);
                ys[rowOffset + c] = wy;
            }
        }

        return (xs, ys);
    }

    private static ProjectedWarpGrid? FinalizeProjectedWarpGrid(
        RasterMapRenderInput input,
        (int Cols, int Rows) gridSize,
        (double[] Xs, double[] Ys) controlPoints)
    {
        var bounds = ComputeFiniteMercatorBounds(controlPoints.Xs, controlPoints.Ys);
        if (bounds is null)
        {
            return null;
        }

        var (mercWidth, mercHeight) = ComputeMercatorCanvasSize(input, gridSize, (controlPoints.Xs, controlPoints.Ys, bounds));
        return new ProjectedWarpGrid
        {
            OutputWidth = input.Width,
            OutputHeight = input.Height,
            Cols = gridSize.Cols,
            Rows = gridSize.Rows,
            ControlX = controlPoints.Xs,
            ControlY = controlPoints.Ys,
            MercatorExtent = bounds,
            MercatorWidth = mercWidth,
            MercatorHeight = mercHeight,
        };
    }

    private static CogMercatorExtent? ComputeFiniteMercatorBounds(double[] xs, double[] ys)
    {
        var hasPoint = false;
        double minX = double.MaxValue;
        double minY = double.MaxValue;
        double maxX = double.MinValue;
        double maxY = double.MinValue;
        for (var i = 0; i < xs.Length; i++)
        {
            var x = xs[i];
            var y = ys[i];
            if (!double.IsFinite(x) || !double.IsFinite(y)
                || Math.Abs(x) > HalfMercatorWorld + 1d
                || Math.Abs(y) > HalfMercatorWorld + 1d)
            {
                continue;
            }

            hasPoint = true;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        if (!hasPoint || maxX <= minX || maxY <= minY)
        {
            return null;
        }

        var padX = (maxX - minX) * 0.01;
        var padY = (maxY - minY) * 0.01;
        return new CogMercatorExtent
        {
            XMin = Math.Max(-HalfMercatorWorld, minX - padX),
            YMin = Math.Max(-HalfMercatorWorld, minY - padY),
            XMax = Math.Min(HalfMercatorWorld, maxX + padX),
            YMax = Math.Min(HalfMercatorWorld, maxY + padY),
        };
    }

    private static (int Width, int Height) ComputeMercatorCanvasSize(
        RasterMapRenderInput input,
        (int Cols, int Rows) gridSize,
        (double[] Xs, double[] Ys, CogMercatorExtent Bounds) mercator)
    {
        var (minStepX, minStepY) = EstimateMinimumPixelStep(input, gridSize, (mercator.Xs, mercator.Ys));
        var spanX = mercator.Bounds.XMax - mercator.Bounds.XMin;
        var spanY = mercator.Bounds.YMax - mercator.Bounds.YMin;
        var maxWidth = Math.Min(MaxProjectedMercatorDimension, Math.Max(input.Width, input.Width * 2));
        var maxHeight = Math.Min(MaxProjectedMercatorDimension, Math.Max(input.Height, input.Height * 2));
        var width = minStepX > 0d
            ? Math.Clamp((int)Math.Ceiling(spanX / minStepX), input.Width, maxWidth)
            : input.Width;
        var height = minStepY > 0d
            ? Math.Clamp((int)Math.Ceiling(spanY / minStepY), input.Height, maxHeight)
            : input.Height;
        return (width, height);
    }

    private static (double StepX, double StepY) EstimateMinimumPixelStep(
        RasterMapRenderInput input,
        (int Cols, int Rows) gridSize,
        (double[] Xs, double[] Ys) points)
    {
        var pixelsPerCol = gridSize.Cols > 1 ? (double)(input.Width - 1) / (gridSize.Cols - 1) : 1d;
        var pixelsPerRow = gridSize.Rows > 1 ? (double)(input.Height - 1) / (gridSize.Rows - 1) : 1d;
        var minStep = double.MaxValue;
        for (var r = 0; r < gridSize.Rows; r++)
        {
            var rowOffset = r * gridSize.Cols;
            for (var c = 0; c < gridSize.Cols; c++)
            {
                var idx = rowOffset + c;
                if (c + 1 < gridSize.Cols)
                {
                    minStep = KeepSmallerPositive(minStep, SegmentStep(points, idx, idx + 1) / pixelsPerCol);
                }

                if (r + 1 < gridSize.Rows)
                {
                    minStep = KeepSmallerPositive(minStep, SegmentStep(points, idx, idx + gridSize.Cols) / pixelsPerRow);
                }
            }
        }

        return minStep < double.MaxValue ? (minStep, minStep) : (0d, 0d);
    }

    private static double KeepSmallerPositive(double currentMin, double candidate)
        => candidate > 0d ? Math.Min(currentMin, candidate) : currentMin;

    private static double SegmentStep((double[] Xs, double[] Ys) points, int fromIndex, int toIndex)
    {
        var x0 = points.Xs[fromIndex];
        var y0 = points.Ys[fromIndex];
        var x1 = points.Xs[toIndex];
        var y1 = points.Ys[toIndex];
        if (!double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1))
        {
            return 0d;
        }

        var dx = x1 - x0;
        return Math.Abs(dx) > HalfMercatorWorld ? 0d : double.Hypot(dx, y1 - y0);
    }

    private static bool HasMercatorWrapJump(double[] xs, int cols, int rows)
    {
        for (var r = 0; r < rows; r++)
        {
            var rowOffset = r * cols;
            for (var c = 0; c < cols; c++)
            {
                var current = xs[rowOffset + c];
                if (!double.IsFinite(current))
                {
                    continue;
                }

                if (c + 1 < cols && IsMercatorWrapJump(current, xs[rowOffset + c + 1]))
                {
                    return true;
                }

                if (r + 1 < rows && IsMercatorWrapJump(current, xs[rowOffset + cols + c]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsMercatorWrapJump(double first, double second)
        => double.IsFinite(second) && Math.Abs(first - second) > HalfMercatorWorld;
}
