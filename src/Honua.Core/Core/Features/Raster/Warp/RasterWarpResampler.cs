// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.Warp;

public sealed record SourceRasterPlane
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required double[] Samples { get; init; }
    public double? NoData { get; init; }
    public byte[]? ValidityMask { get; init; }
}

public readonly record struct RasterSample
{
    public bool IsValid { get; init; }
    public double Value { get; init; }

    public static RasterSample Valid(double value) => new() { IsValid = true, Value = value };
}

public sealed record SampleCoordinateGrid
{
    public required int OutputWidth { get; init; }
    public required int OutputHeight { get; init; }
    public required double[] SourceX { get; init; }
    public required double[] SourceY { get; init; }
}

public sealed record ResampledPlane(double[] Values, byte[] Mask);

public static class RasterWarpResampler
{
    public static RasterSample SampleNearest(SourceRasterPlane plane, double sourceX, double sourceY)
    {
        ArgumentNullException.ThrowIfNull(plane);
        if (!double.IsFinite(sourceX) || !double.IsFinite(sourceY))
        {
            return default;
        }

        var x = (int)Math.Floor(sourceX);
        var y = (int)Math.Floor(sourceY);
        return ReadPixel(plane, x, y);
    }

    public static RasterSample SampleBilinear(SourceRasterPlane plane, double sourceX, double sourceY)
    {
        ArgumentNullException.ThrowIfNull(plane);
        if (!SampleNearest(plane, sourceX, sourceY).IsValid)
        {
            return default;
        }

        var shiftedX = sourceX - 0.5;
        var shiftedY = sourceY - 0.5;
        var x0 = (int)Math.Floor(shiftedX);
        var y0 = (int)Math.Floor(shiftedY);

        // Within half a pixel of the image edge the outer neighbour does not exist, so the edge pixel stands in for it.
        var (left, right) = (Math.Max(x0, 0), Math.Min(x0 + 1, plane.Width - 1));
        var (above, below) = (Math.Max(y0, 0), Math.Min(y0 + 1, plane.Height - 1));
        var p00 = ReadPixel(plane, left, above);
        var p10 = ReadPixel(plane, right, above);
        var p01 = ReadPixel(plane, left, below);
        var p11 = ReadPixel(plane, right, below);

        // Any masked or nodata neighbour falls back to nearest so nodata never bleeds.
        if (!p00.IsValid || !p10.IsValid || !p01.IsValid || !p11.IsValid)
        {
            return SampleNearest(plane, sourceX, sourceY);
        }

        var fx = shiftedX - x0;
        var fy = shiftedY - y0;
        var top = p00.Value + ((p10.Value - p00.Value) * fx);
        var bottom = p01.Value + ((p11.Value - p01.Value) * fx);
        return RasterSample.Valid(top + ((bottom - top) * fy));
    }

    public static ResampledPlane ResamplePlane(
        SourceRasterPlane source,
        SampleCoordinateGrid grid,
        RasterResampling resampling)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(grid);

        var count = ValidateResampleInputs(source, grid);
        var values = new double[count];
        var mask = new byte[count];
        for (var i = 0; i < count; i++)
        {
            var sample = resampling == RasterResampling.Bilinear
                ? SampleBilinear(source, grid.SourceX[i], grid.SourceY[i])
                : SampleNearest(source, grid.SourceX[i], grid.SourceY[i]);
            if (sample.IsValid)
            {
                values[i] = sample.Value;
                mask[i] = byte.MaxValue;
            }
            else if (source.NoData is { } noData)
            {
                values[i] = noData;
            }
        }

        return new ResampledPlane(values, mask);
    }

    private static int ValidateResampleInputs(SourceRasterPlane source, SampleCoordinateGrid grid)
    {
        if (grid.OutputWidth <= 0 || grid.OutputHeight <= 0)
        {
            throw new ArgumentException("Coordinate grid dimensions must be positive.", nameof(grid));
        }

        if (source.Width <= 0 || source.Height <= 0)
        {
            throw new ArgumentException("Source plane dimensions must be positive.", nameof(source));
        }

        var count = checked(grid.OutputWidth * grid.OutputHeight);
        if (grid.SourceX.Length < count || grid.SourceY.Length < count)
        {
            throw new ArgumentException("Coordinate grid arrays must contain at least OutputWidth * OutputHeight entries.", nameof(grid));
        }

        var sourceCount = checked(source.Width * source.Height);
        if (source.Samples.Length < sourceCount)
        {
            throw new ArgumentException("Source plane samples must contain at least Width * Height entries.", nameof(source));
        }

        if (source.ValidityMask is not null && source.ValidityMask.Length < sourceCount)
        {
            throw new ArgumentException("Source plane validity mask must contain at least Width * Height entries.", nameof(source));
        }

        return count;
    }

    private static RasterSample ReadPixel(SourceRasterPlane plane, int x, int y)
    {
        if (x < 0 || y < 0 || x >= plane.Width || y >= plane.Height)
        {
            return default;
        }

        var index = (y * plane.Width) + x;
        if (plane.ValidityMask is not null && plane.ValidityMask[index] == 0)
        {
            return default;
        }

        var value = plane.Samples[index];
        if (double.IsNaN(value))
        {
            return default;
        }

        if (plane.NoData is { } noData && value.CompareTo(noData) == 0)
        {
            return default;
        }

        return RasterSample.Valid(value);
    }
}
