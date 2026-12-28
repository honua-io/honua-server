// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Rasters.Warp;
using RenderResampling = Honua.Core.Features.Raster.Rendering.RasterResampling;

namespace Honua.Core.Features.Raster.ZarrParser;

public sealed record ZarrTileRenderInput
{
    public required ZarrSubsetResult Result { get; init; }

    public required ZarrTileSlicePlan Slice { get; init; }

    public required RasterRenderSpec Spec { get; init; }

    public int TileSize { get; init; } = ZarrTileRenderer.DefaultTileSize;

    public object? FillValue { get; init; }
}

// Builds a RasterBlock from a decoded Zarr tile slice and renders it through RasterBlockRenderer
// when caller-supplied RasterRenderSpec parameters are active on a datacube tile request.
public static class ZarrTileBlockBuilder
{
    public static RasterSampleType? ResolveSampleType(string dtype)
    {
        var normalized = ZarrTileRenderer.Normalize(dtype.Trim()).ToLowerInvariant();
        return normalized switch
        {
            "u1" or "b1" or "uint8" or "bool" => RasterSampleType.Unsigned8,
            "i1" or "int8" => RasterSampleType.Signed8,
            "u2" or "uint16" => RasterSampleType.Unsigned16,
            "i2" or "int16" => RasterSampleType.Signed16,
            "u4" or "uint32" => RasterSampleType.Unsigned32,
            "i4" or "int32" => RasterSampleType.Signed32,
            "f4" or "float32" => RasterSampleType.Floating32,
            "f8" or "i8" or "u8" or "float64" or "int64" or "uint64" => RasterSampleType.Floating64,
            _ => null,
        };
    }

    public static byte[] RenderPng(ZarrTileRenderInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var block = BuildBlock(input);
        var rgba = RasterBlockRenderer.RenderRgba(block, input.Spec, default);
        return PngEncoder.Encode(rgba, input.TileSize, input.TileSize);
    }

    public static RasterBlock BuildBlock(ZarrTileRenderInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Result);
        ArgumentNullException.ThrowIfNull(input.Slice);
        ArgumentNullException.ThrowIfNull(input.Spec);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(input.TileSize);

        var sampleType = ResolveSampleType(input.Result.DataType)
            ?? throw new InvalidOperationException($"Zarr dtype '{input.Result.DataType}' is not supported for tile rendering.");
        var layout = ResolveLayout(input.Result, input.Slice);
        var valuesPool = ArrayPool<double>.Shared.Rent(layout.ValueCount);
        try
        {
            var values = valuesPool.AsSpan(0, layout.ValueCount);
            DecodeWithNoDataPolicy(input, values);
            return SampleToBlock(
                new SourceGrid(values, layout),
                input.Slice,
                new BlockOutputOptions(input.TileSize, sampleType, input.Spec.Resampling));
        }
        finally
        {
            ArrayPool<double>.Shared.Return(valuesPool);
        }
    }

    private static void DecodeWithNoDataPolicy(ZarrTileRenderInput input, Span<double> destination)
    {
        var effectiveFill = input.Spec.NoData.HasValue ? null : input.FillValue;
        var decodeSpec = new ZarrBufferDecodeSpec
        {
            NormalizedDtype = ZarrTileRenderer.Normalize(input.Result.DataType),
            FillValue = effectiveFill,
        };
        if (!ZarrValueDecoder.TryDecodeBufferWithFill(input.Result.Data, decodeSpec, destination))
        {
            throw new InvalidOperationException($"Zarr dtype '{input.Result.DataType}' is not supported for tile rendering.");
        }

        if (input.Spec.NoData is { } overrideCode && double.IsFinite(overrideCode))
        {
            MaskOverrideNoData(destination, overrideCode);
        }
    }

    private static void MaskOverrideNoData(Span<double> destination, double overrideCode)
    {
        for (var i = 0; i < destination.Length; i++)
        {
            if (double.IsFinite(destination[i]) && CogNoData.Matches(destination[i], overrideCode))
            {
                destination[i] = double.NaN;
            }
        }
    }

    private static RasterBlock SampleToBlock(SourceGrid grid, ZarrTileSlicePlan slice, BlockOutputOptions output)
    {
        var frame = BuildSampleFrame(grid.Layout, slice, output);
        for (var py = 0; py < output.TileSize; py++)
        {
            SampleTileRow(grid, frame, py);
        }

        return new RasterBlock
        {
            Width = output.TileSize,
            Height = output.TileSize,
            Bands = [frame.Plane],
            Mask = frame.Mask,
            SourceSampleType = output.SampleType,
            BandNames = ["b1"],
            NoData = null,
        };
    }

    private static TileSampleFrame BuildSampleFrame(GridLayout layout, ZarrTileSlicePlan slice, BlockOutputOptions output)
    {
        var pixelCount = checked(output.TileSize * output.TileSize);
        var gridYMin = slice.GridYMax - (layout.Height * slice.CellHeight);
        var tileBounds = slice.TileBounds ?? new ZarrTileBounds(
            slice.GridXMin,
            gridYMin,
            slice.GridXMin + (layout.Width * slice.CellWidth),
            slice.GridYMax);
        var roundBlended = output.Resampling == RenderResampling.Bilinear
            && output.SampleType is not (RasterSampleType.Floating32 or RasterSampleType.Floating64);

        return new TileSampleFrame
        {
            Slice = slice,
            TileBounds = tileBounds,
            GridYMin = gridYMin,
            SpanX = tileBounds.MaxX - tileBounds.MinX,
            SpanY = tileBounds.MaxY - tileBounds.MinY,
            TileSize = output.TileSize,
            Resampling = output.Resampling,
            RoundBlended = roundBlended,
            Plane = new double[pixelCount],
            Mask = new byte[pixelCount],
        };
    }

    private static void SampleTileRow(SourceGrid grid, TileSampleFrame frame, int py)
    {
        var wy = frame.TileBounds.MaxY - (((py + 0.5) / frame.TileSize) * frame.SpanY);
        var cellY = frame.Slice.YAxisAscending
            ? (wy - frame.GridYMin) / frame.Slice.CellHeight
            : (frame.Slice.GridYMax - wy) / frame.Slice.CellHeight;
        var rowOffset = py * frame.TileSize;

        for (var px = 0; px < frame.TileSize; px++)
        {
            var wx = frame.TileBounds.MinX + (((px + 0.5) / frame.TileSize) * frame.SpanX);
            var cellX = (wx - frame.Slice.GridXMin) / frame.Slice.CellWidth;
            var value = SampleCell(grid, new CellSamplePoint(cellX, cellY), frame.Resampling);
            if (double.IsFinite(value))
            {
                var index = rowOffset + px;
                frame.Plane[index] = frame.RoundBlended ? Math.Round(value) : value;
                frame.Mask[index] = byte.MaxValue;
            }
        }
    }

    private static double SampleCell(SourceGrid grid, CellSamplePoint point, RenderResampling resampling)
    {
        var centre = grid.ValueAt((int)Math.Floor(point.X), (int)Math.Floor(point.Y));
        if (resampling == RenderResampling.Nearest || double.IsNaN(centre))
        {
            return centre;
        }

        var fx = point.X - 0.5;
        var fy = point.Y - 0.5;
        var x0 = (int)Math.Floor(fx);
        var y0 = (int)Math.Floor(fy);
        var tx = fx - x0;
        var ty = fy - y0;

        var v00 = Coalesce(grid.ValueAt(x0, y0), centre);
        var v10 = Coalesce(grid.ValueAt(x0 + 1, y0), centre);
        var v01 = Coalesce(grid.ValueAt(x0, y0 + 1), centre);
        var v11 = Coalesce(grid.ValueAt(x0 + 1, y0 + 1), centre);
        var top = v00 + ((v10 - v00) * tx);
        var bottom = v01 + ((v11 - v01) * tx);
        return top + ((bottom - top) * ty);
    }

    private static double Coalesce(double value, double fallback)
        => double.IsNaN(value) ? fallback : value;

    private static GridLayout ResolveLayout(ZarrSubsetResult result, ZarrTileSlicePlan slice)
    {
        var height = result.Shape[slice.YDimensionIndex];
        var width = result.Shape[slice.XDimensionIndex];
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException("Zarr tile slice has no spatial extent.");
        }

        var (strideY, strideX) = ZarrTileRenderer.ComputeSpatialStrides(result.Shape, slice.YDimensionIndex, slice.XDimensionIndex);
        var elementSize = ElementSize(ZarrTileRenderer.Normalize(result.DataType), result.DataType);
        return new GridLayout
        {
            Width = width,
            Height = height,
            StrideX = strideX,
            StrideY = strideY,
            ValueCount = result.Data.Length / elementSize,
        };
    }

    private static int ElementSize(string normalized, string original) => normalized switch
    {
        "i1" or "u1" or "b1" => 1,
        "i2" or "u2" => 2,
        "f4" or "i4" or "u4" => 4,
        "f8" or "i8" or "u8" => 8,
        _ => throw new InvalidOperationException($"Zarr dtype '{original}' is not supported for tile rendering."),
    };

    private readonly record struct GridLayout
    {
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int StrideX { get; init; }
        public required int StrideY { get; init; }
        public required int ValueCount { get; init; }
    }

    private readonly record struct BlockOutputOptions(int TileSize, RasterSampleType SampleType, RenderResampling Resampling);

    private readonly record struct CellSamplePoint(double X, double Y);

    private readonly record struct TileSampleFrame
    {
        public required ZarrTileSlicePlan Slice { get; init; }
        public required ZarrTileBounds TileBounds { get; init; }
        public required double GridYMin { get; init; }
        public required double SpanX { get; init; }
        public required double SpanY { get; init; }
        public required int TileSize { get; init; }
        public required RenderResampling Resampling { get; init; }
        public required bool RoundBlended { get; init; }
        public required double[] Plane { get; init; }
        public required byte[] Mask { get; init; }
    }

    private readonly ref struct SourceGrid(ReadOnlySpan<double> values, GridLayout layout)
    {
        private readonly ReadOnlySpan<double> _values = values;

        public GridLayout Layout { get; } = layout;

        public double ValueAt(int gx, int gy)
        {
            if ((uint)gx >= (uint)Layout.Width || (uint)gy >= (uint)Layout.Height)
            {
                return double.NaN;
            }

            var index = (gy * Layout.StrideY) + (gx * Layout.StrideX);
            var value = index >= 0 && index < _values.Length ? _values[index] : double.NaN;
            return double.IsFinite(value) ? value : double.NaN;
        }
    }
}
