// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalOutputGridGuard
{
    public static bool TryAdmit(long width, long height, GdalWorkerOptions options, out string error)
        => TryAdmitWithFootprint(width, height, bytesPerPixel: 8L, options, out error);

    public static bool TryAdmitWithFootprint(
        long width,
        long height,
        long bytesPerPixel,
        GdalWorkerOptions options,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(options);
        error = "";

        if (width < 1 || height < 1)
        {
            error = "requested output grid width and height must both be positive";
            return false;
        }

        if (bytesPerPixel <= 0)
        {
            error = "estimated output bytes per pixel must be positive";
            return false;
        }

        if (width > options.MaxRasterWidth)
        {
            error = $"requested output grid width {width.ToString(CultureInfo.InvariantCulture)} exceeds configured MaxRasterWidth={options.MaxRasterWidth.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        if (height > options.MaxRasterHeight)
        {
            error = $"requested output grid height {height.ToString(CultureInfo.InvariantCulture)} exceeds configured MaxRasterHeight={options.MaxRasterHeight.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        // width and height are each already bounded by the int-typed MaxRasterWidth /
        // MaxRasterHeight caps above, so the product cannot exceed int.MaxValue² and can
        // never overflow Int64 — no checked-multiply / overflow guard is needed here.
        long pixels = width * height;

        if (pixels > options.MaxRasterPixels)
        {
            error = $"requested output grid pixel count {pixels.ToString(CultureInfo.InvariantCulture)} (width×height) exceeds configured MaxRasterPixels={options.MaxRasterPixels.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        if (pixels > (double)options.MaxDecodedRasterBytes / bytesPerPixel)
        {
            error = $"estimated output grid size {pixels.ToString(CultureInfo.InvariantCulture)} pixels × {bytesPerPixel.ToString(CultureInfo.InvariantCulture)} bytes/pixel exceeds configured MaxDecodedRasterBytes={options.MaxDecodedRasterBytes.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        return true;
    }

    public static bool TryAdmitResolution(
        double extentX,
        double extentY,
        double cellSizeX,
        double cellSizeY,
        GdalWorkerOptions options,
        out string error)
        => TryAdmitResolutionWithFootprint(
            extentX,
            extentY,
            cellSizeX,
            cellSizeY,
            bytesPerPixel: 8,
            options,
            out error);

    public static bool TryAdmitResolutionWithFootprint(
        double extentX,
        double extentY,
        double cellSizeX,
        double cellSizeY,
        long bytesPerPixel,
        GdalWorkerOptions options,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(options);
        error = "";

        if (!IsPositiveFinite(cellSizeX) || !IsPositiveFinite(cellSizeY))
        {
            error = "target cell size must be a positive finite number";
            return false;
        }

        if (bytesPerPixel <= 0)
        {
            error = "estimated output bytes per pixel must be positive";
            return false;
        }

        if (!double.IsFinite(extentX) || !double.IsFinite(extentY))
        {
            error = "input extent must be finite";
            return false;
        }

        // A zero/degenerate finite extent in both axes (single point or empty envelope) has no span to bound.
        // When only one axis is zero (e.g., a horizontal/vertical 1D line), the non-zero axis still spans
        // multiple output pixels and must be checked with the zero axis clamped to 1 pixel.
        if (extentX <= 0d && extentY <= 0d)
        {
            return true;
        }

        // One output pixel per target cell across the extent, rounded up — the grid
        // gdalwarp / gdal_rasterize materialize for -tr.
        double width = extentX <= 0d ? 1d : Math.Ceiling(extentX / cellSizeX);
        double height = extentY <= 0d ? 1d : Math.Ceiling(extentY / cellSizeY);

        if (!double.IsFinite(width) || width > options.MaxRasterWidth)
        {
            error = $"derived output grid width {Format(width)} (input extent {Format(extentX)} ÷ target cell size {Format(cellSizeX)}) exceeds configured MaxRasterWidth={options.MaxRasterWidth.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        if (!double.IsFinite(height) || height > options.MaxRasterHeight)
        {
            error = $"derived output grid height {Format(height)} (input extent {Format(extentY)} ÷ target cell size {Format(cellSizeY)}) exceeds configured MaxRasterHeight={options.MaxRasterHeight.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        // width and height are each already <= the int-typed width/height caps here, so
        // the product is <= int.MaxValue² and is represented exactly by a Double for the
        // comparisons below — no Int64 overflow is possible.
        double pixels = width * height;

        if (pixels > options.MaxRasterPixels)
        {
            error = $"derived output grid pixel count {Format(pixels)} (input extent ÷ target cell size) exceeds configured MaxRasterPixels={options.MaxRasterPixels.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        // Rasterize/grid callers use the single-band Float64 default; resample supplies
        // the source band count and sample width that gdalwarp preserves.
        // Divide in double space (widen the long numerator) rather than truncating
        // integer division first: MaxDecodedRasterBytes is not guaranteed to be a
        // multiple of the output footprint, and a floored integer threshold would reject a
        // pixel count that is actually still within the configured byte budget.
        if (pixels > (double)options.MaxDecodedRasterBytes / bytesPerPixel)
        {
            error = $"estimated output grid size {Format(pixels)} pixels × {bytesPerPixel.ToString(CultureInfo.InvariantCulture)} bytes/pixel exceeds configured MaxDecodedRasterBytes={options.MaxDecodedRasterBytes.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        RasterExecutionRecorder.Current?.ObservePlannedOutput(pixels);
        return true;
    }

    internal sealed class GridAdmissionDecision
    {
        public bool IsAdmitted { get; init; }

        public bool RequiresProbe { get; init; }

        public string Error { get; init; } = "";

        public static GridAdmissionDecision Admitted { get; } = new() { IsAdmitted = true };

        public static GridAdmissionDecision Rejected(string error) => new() { IsAdmitted = false, Error = error };

        public static GridAdmissionDecision NeedsProbe(string reason) => new()
        {
            IsAdmitted = false,
            RequiresProbe = true,
            Error = reason,
        };
    }

    private sealed class GridResolutionRequest
    {
        public double ExtentX { get; init; }

        public double ExtentY { get; init; }

        public double CellSizeX { get; init; }

        public double CellSizeY { get; init; }

        public long BytesPerPixel { get; init; }

        public static GridResolutionRequest ForPixels(
            GdalRasterDimensionGuard.RasterDimensions dims,
            long bytesPerPixel) => new()
            {
                ExtentX = dims.Width,
                ExtentY = dims.Height,
                CellSizeX = 1d,
                CellSizeY = 1d,
                BytesPerPixel = bytesPerPixel,
            };

        public static GridResolutionRequest FromBounds(GeoTiffBounds bounds, long bytesPerPixel) => new()
        {
            ExtentX = bounds.MaxX - bounds.MinX,
            ExtentY = bounds.MaxY - bounds.MinY,
            CellSizeX = bounds.ScaleX,
            CellSizeY = bounds.ScaleY,
            BytesPerPixel = bytesPerPixel,
        };
    }

    private static GridAdmissionDecision EvaluateResolution(
        GridResolutionRequest request,
        GdalWorkerOptions options)
        => TryAdmitResolutionWithFootprint(
            request.ExtentX,
            request.ExtentY,
            request.CellSizeX,
            request.CellSizeY,
            request.BytesPerPixel,
            options,
            out var error)
            ? GridAdmissionDecision.Admitted
            : GridAdmissionDecision.Rejected(error);

    private static long ComputeBytesPerPixel(GdalRasterDimensionGuard.RasterDimensions dims)
        => dims.Bands > 0 && dims.BitsPerSample > 0
            ? checked((long)dims.Bands * ((dims.BitsPerSample + 7L) / 8L))
            : 8L;

    private static long ComputeOutputBytesPerPixel(GdalRasterDimensionGuard.RasterDimensions dims, int extraBands)
    {
        var bytesPerSample = dims.BitsPerSample > 0 ? (dims.BitsPerSample + 7L) / 8L : 8L;
        return ComputeBytesPerPixel(dims) + checked((long)Math.Max(0, extraBands) * bytesPerSample);
    }

    private static bool IsPositiveFinite(double value) => double.IsFinite(value) && value > 0d;

    private static string Format(double value) => value.ToString("F0", CultureInfo.InvariantCulture);
}
