// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.GeoZarr;
using Honua.Core.Features.Raster.Rendering;

namespace Honua.Core.Features.Raster.ZarrParser;

public readonly record struct ZarrTileBounds(double MinX, double MinY, double MaxX, double MaxY);

public sealed record ZarrTileSliceRequest
{
    public required ZarrStoreMetadata Metadata { get; init; }

    public string? Variable { get; init; }

    public required ZarrTileBounds Bounds { get; init; }

    public (DateTimeOffset? Start, DateTimeOffset? End)? Datetime { get; init; }

    public int? VerticalIndex { get; init; }

    public required long MaxOutputBytes { get; init; }

    public int? TargetPixelWidth { get; init; }

    public int? TargetPixelHeight { get; init; }

    public int CellMargin { get; init; }

    public Func<ZarrCoverageSubsetPlan, bool>? AdmitsMarginRead { get; init; }
}

public sealed record ZarrTileSlicePlanResult(ZarrTileSlicePlan? Plan, string? Error);

public sealed record ZarrTileSlicePlan(
    ZarrCoverageSubsetPlan Plan,
    int YDimensionIndex,
    int XDimensionIndex,
    double GridXMin,
    double GridYMax,
    double CellWidth,
    double CellHeight,
    bool YAxisAscending = false)
{
    public ZarrTileBounds? TileBounds { get; init; }

    public string? MultiscaleAssetPath { get; init; }

    public ZarrRequestedCells? RequestedCells { get; init; }
}

public readonly record struct ZarrRequestedCells
{
    public required int XOffset { get; init; }

    public required int YOffset { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }
}

public static class ZarrTileSlicePlanner
{
    private const int MaxMarginReadGrowth = 2;

    public static long MaxReadBytesWithMargin(long maxOutputBytes) => checked(maxOutputBytes * MaxMarginReadGrowth);

    public static int CellMarginFor(RasterResampling resampling)
        => resampling == RasterResampling.Bilinear ? 1 : 0;

    public static int CellMarginFor(ResamplingAlgorithm resampling) => resampling switch
    {
        ResamplingAlgorithm.Bilinear => 1,
        ResamplingAlgorithm.Bicubic or ResamplingAlgorithm.Lanczos => 2,
        _ => 0,
    };

    public static bool TryPlan(
        ZarrStoreMetadata metadata,
        string? variable,
        ZarrTileBounds bounds,
        (DateTimeOffset? Start, DateTimeOffset? End)? datetime,
        int? verticalIndex,
        long maxOutputBytes,
        out ZarrTileSlicePlan? plan,
        out string? error)
    {
        var result = Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Variable = variable,
            Bounds = bounds,
            Datetime = datetime,
            VerticalIndex = verticalIndex,
            MaxOutputBytes = maxOutputBytes,
            TargetPixelWidth = ZarrTileRenderer.DefaultTileSize,
            TargetPixelHeight = ZarrTileRenderer.DefaultTileSize,
        });
        plan = result.Plan;
        error = result.Error;
        return plan is not null;
    }

    public static ZarrTileSlicePlanResult Plan(ZarrTileSliceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Metadata);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxOutputBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(request.CellMargin);

        var metadata = request.Metadata;
        if (metadata.Srid <= 0 || !HasDeclaredExtent(metadata.Extent))
        {
            return new ZarrTileSlicePlanResult(null, "The coverage is not georeferenced; tile rendering requires a declared CRS and extent.");
        }

        var selectedLevel = GeoZarrMultiscaleResolver.SelectForTarget(
            metadata,
            new GeoZarrResolutionTarget
            {
                RequestedVariable = request.Variable,
                Bounds = request.Bounds,
                TargetPixelWidth = request.TargetPixelWidth,
                TargetPixelHeight = request.TargetPixelHeight,
            });

        var effectiveMetadata = selectedLevel is null
            ? metadata
            : metadata with { Extent = selectedLevel.Extent, YAxisAscending = selectedLevel.YAxisAscending };
        string? resolveError = null;
        var array = selectedLevel?.Array ?? ResolveArray(effectiveMetadata, request.Variable, out resolveError);
        if (array is null)
        {
            return new ZarrTileSlicePlanResult(null, resolveError ?? "The coverage variable could not be resolved.");
        }

        return PlanAgainstArray(request, effectiveMetadata, (array, selectedLevel?.AssetPath));
    }

    private static bool HasDeclaredExtent(RasterExtent extent)
        => HasFiniteOrderedExtent(extent) && extent.Srid is not <= 0;

    private static bool HasFiniteOrderedExtent(RasterExtent extent)
        => double.IsFinite(extent.XMin)
           && double.IsFinite(extent.YMin)
           && double.IsFinite(extent.XMax)
           && double.IsFinite(extent.YMax)
           && extent.XMax > extent.XMin
           && extent.YMax > extent.YMin;

    private readonly record struct GridWindow
    {
        public required ZarrArrayMetadata Array { get; init; }

        public required int XDim { get; init; }

        public required int YDim { get; init; }

        public required int XStart { get; init; }

        public required int XStop { get; init; }

        public required int YStart { get; init; }

        public required int YStop { get; init; }

        public required double CellWidth { get; init; }

        public required double CellHeight { get; init; }
    }

    private static ZarrTileSlicePlanResult PlanAgainstArray(
        ZarrTileSliceRequest request,
        ZarrStoreMetadata metadata,
        (ZarrArrayMetadata Array, string? AssetPath) target)
    {
        var (window, windowError) = ComputeGridWindow(metadata, target.Array, request.Bounds);
        if (window is not { } resolvedWindow)
        {
            return new ZarrTileSlicePlanResult(null, windowError);
        }

        var (subsets, subsetError) = BuildSubsets(request, metadata, resolvedWindow);
        if (subsets is null)
        {
            return new ZarrTileSlicePlanResult(null, subsetError);
        }

        if (!ZarrCoverageSubsetPlanner.TryPlan(metadata, target.Array.Name, subsets, request.MaxOutputBytes, out var subsetPlan, out var planError))
        {
            return new ZarrTileSlicePlanResult(null, planError);
        }

        var plan = BuildSlicePlan(metadata, request.Bounds, (WithCellMargin(subsetPlan!, resolvedWindow, request), resolvedWindow, target.AssetPath));
        return new ZarrTileSlicePlanResult(plan, null);
    }

    // A margin that breaks the read limits or the caller's budget is dropped, so it never refuses a window that fits without it.
    private static ZarrCoverageSubsetPlan WithCellMargin(
        ZarrCoverageSubsetPlan requested,
        GridWindow window,
        ZarrTileSliceRequest request)
    {
        if (request.CellMargin == 0)
        {
            return requested;
        }

        var start = (int[])requested.Request.Start.Clone();
        var stop = (int[])requested.Request.Stop.Clone();
        foreach (var dimension in (ReadOnlySpan<int>)[window.XDim, window.YDim])
        {
            start[dimension] = Math.Max(0, start[dimension] - request.CellMargin);
            stop[dimension] = Math.Min(requested.Array.Shape[dimension], stop[dimension] + request.CellMargin);
        }

        var widened = requested with { Request = requested.Request with { Start = start, Stop = stop } };
        return ZarrSubsetReader.FitsReadLimits(widened.Array, widened.Request, MaxReadBytesWithMargin(request.MaxOutputBytes))
               && request.AdmitsMarginRead?.Invoke(widened) is not false
            ? widened
            : requested;
    }

    private static (GridWindow? Window, string? Error) ComputeGridWindow(
        ZarrStoreMetadata metadata,
        ZarrArrayMetadata array,
        ZarrTileBounds bounds)
    {
        var xDim = FindSpatialDimension(metadata, array, isX: true);
        var yDim = FindSpatialDimension(metadata, array, isX: false);
        if (xDim < 0 || yDim < 0)
        {
            return (null, "The coverage variable does not declare resolvable X and Y dimensions for tile rendering.");
        }

        if (!double.IsFinite(bounds.MinX) || !double.IsFinite(bounds.MinY)
            || !double.IsFinite(bounds.MaxX) || !double.IsFinite(bounds.MaxY))
        {
            return (null, "The requested tile bounds must be finite.");
        }

        var extent = metadata.Extent;
        var width = array.Shape[xDim];
        var height = array.Shape[yDim];
        if (width <= 0 || height <= 0 || !HasFiniteOrderedExtent(extent))
        {
            return (null, "The coverage extent or grid dimensions are degenerate; tile rendering is unavailable.");
        }

        var (xStart, xStop) = ZarrSpatialAxisCells.AlongX(metadata, width).Overlapping(bounds.MinX, bounds.MaxX);
        var (yStart, yStop) = ZarrSpatialAxisCells.AlongY(metadata, height).Overlapping(bounds.MinY, bounds.MaxY);
        if (xStop <= xStart || yStop <= yStart)
        {
            return (null, "The requested tile does not intersect the coverage extent.");
        }

        var cellWidth = (extent.XMax - extent.XMin) / width;
        var cellHeight = (extent.YMax - extent.YMin) / height;
        return (new GridWindow
        {
            Array = array,
            XDim = xDim,
            YDim = yDim,
            XStart = xStart,
            XStop = xStop,
            YStart = yStart,
            YStop = yStop,
            CellWidth = cellWidth,
            CellHeight = cellHeight,
        }, null);
    }

    private static ZarrTileSlicePlan BuildSlicePlan(
        ZarrStoreMetadata metadata,
        ZarrTileBounds bounds,
        (ZarrCoverageSubsetPlan Subset, GridWindow Window, string? AssetPath) details)
    {
        var extent = metadata.Extent;
        var subsetRequest = details.Subset.Request;
        var gridXMin = extent.XMin + (subsetRequest.Start[details.Window.XDim] * details.Window.CellWidth);
        var gridYMax = metadata.YAxisAscending
            ? extent.YMin + (subsetRequest.Stop[details.Window.YDim] * details.Window.CellHeight)
            : extent.YMax - (subsetRequest.Start[details.Window.YDim] * details.Window.CellHeight);

        return new ZarrTileSlicePlan(
            details.Subset,
            YDimensionIndex: details.Window.YDim,
            XDimensionIndex: details.Window.XDim,
            GridXMin: gridXMin,
            GridYMax: gridYMax,
            CellWidth: details.Window.CellWidth,
            CellHeight: details.Window.CellHeight,
            YAxisAscending: metadata.YAxisAscending)
        {
            TileBounds = bounds,
            MultiscaleAssetPath = details.AssetPath,
            RequestedCells = new ZarrRequestedCells
            {
                XOffset = details.Window.XStart - subsetRequest.Start[details.Window.XDim],
                YOffset = details.Window.YStart - subsetRequest.Start[details.Window.YDim],
                Width = details.Window.XStop - details.Window.XStart,
                Height = details.Window.YStop - details.Window.YStart,
            },
        };
    }

    private static (List<ZarrCoverageDimensionSubset>? Subsets, string? Error) BuildSubsets(
        ZarrTileSliceRequest request,
        ZarrStoreMetadata metadata,
        GridWindow window)
    {
        var array = window.Array;
        var subsets = new List<ZarrCoverageDimensionSubset>(array.Shape.Length)
        {
            new(array.DimensionNames[window.XDim], window.XStart, window.XStop),
            new(array.DimensionNames[window.YDim], window.YStart, window.YStop),
        };

        for (var i = 0; i < array.Shape.Length; i++)
        {
            if (i == window.XDim || i == window.YDim)
            {
                continue;
            }

            var (subset, error) = ResolveNonSpatialSubset(request, metadata, (array, i));
            if (subset is null)
            {
                return (null, error);
            }

            subsets.Add(subset);
        }

        return (subsets, null);
    }

    private static (ZarrCoverageDimensionSubset? Subset, string? Error) ResolveNonSpatialSubset(
        ZarrTileSliceRequest request,
        ZarrStoreMetadata metadata,
        (ZarrArrayMetadata Array, int DimIndex) target)
    {
        var name = target.Array.DimensionNames[target.DimIndex];
        var axisLength = target.Array.Shape[target.DimIndex];
        var isTime = metadata.TemporalDimension is { } t &&
            string.Equals(t, name, StringComparison.OrdinalIgnoreCase);

        if (isTime)
        {
            return TryResolveTimeIndex(metadata, axisLength, request.Datetime, out var timeIndex, out var timeError)
                ? (new ZarrCoverageDimensionSubset(name, timeIndex, timeIndex + 1), null)
                : (null, timeError);
        }

        var index = request.VerticalIndex ?? 0;
        if (index < 0 || index >= axisLength)
        {
            var error = string.Create(
                CultureInfo.InvariantCulture,
                $"The requested index {index} on dimension '{name}' is outside the axis range [0, {axisLength - 1}].");
            return (null, error);
        }

        return (new ZarrCoverageDimensionSubset(name, index, index + 1), null);
    }

    private static ZarrArrayMetadata? ResolveArray(ZarrStoreMetadata metadata, string? variable, out string? error)
    {
        error = null;
        if (metadata.Arrays.Length == 0)
        {
            error = "The Zarr store does not expose any variables.";
            return null;
        }

        var resolved = string.IsNullOrWhiteSpace(variable)
            ? metadata.PrimaryVariable ?? metadata.Arrays[0].Name
            : variable;

        var match = metadata.Arrays.FirstOrDefault(candidate => string.Equals(candidate.Name, resolved, StringComparison.Ordinal));
        if (match is not null)
        {
            return match;
        }

        error = $"Variable '{resolved}' is not available in the coverage.";
        return null;
    }

    private static int FindSpatialDimension(ZarrStoreMetadata metadata, ZarrArrayMetadata array, bool isX)
    {
        var declared = isX ? metadata.SpatialXDimension : metadata.SpatialYDimension;
        for (var i = 0; i < array.DimensionNames.Length; i++)
        {
            var name = array.DimensionNames[i];
            if (declared is not null)
            {
                if (string.Equals(declared, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
                continue;
            }

            var lower = name.ToLowerInvariant();
            var matches = isX
                ? lower is "x" or "lon" or "longitude"
                : lower is "y" or "lat" or "latitude";
            if (matches)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryResolveTimeIndex(
        ZarrStoreMetadata metadata,
        int axisLength,
        (DateTimeOffset? Start, DateTimeOffset? End)? datetime,
        out int index,
        out string? error)
    {
        index = 0;
        error = null;

        // No datetime requested: default to the first (index 0) sample.
        if (datetime is not { } window || (window.Start is null && window.End is null))
        {
            return true;
        }

        if (metadata.Temporal is not { } temporal)
        {
            error = "The coverage does not declare a resolvable time axis for the requested datetime.";
            return false;
        }

        if (!CfTimeAxisIndexer.TryResolveTimeIndexRange(
                temporal.Start,
                temporal.End,
                temporal.StepCount,
                window.Start,
                window.End,
                out var low,
                out var high,
                out error))
        {
            return false;
        }

        // A tile renders a single slice: take the low end of the resolved range,
        // clamped to the axis.
        index = Math.Clamp(low, 0, Math.Max(0, axisLength - 1));
        _ = high;
        return true;
    }
}
