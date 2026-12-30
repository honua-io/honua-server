// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using SkiaSharp;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicRasterSupport
{
    private readonly struct PixelSampleGrid
    {
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int RowBytes { get; init; }
        public required CogMercatorExtent Extent { get; init; }
    }

    private static byte[]? WarpMercatorImageToProjectedPng(
        SKImage mercatorImage,
        CogMercatorExtent mercatorExtent,
        ProjectedWarpGrid grid)
    {
        var spanX = mercatorExtent.XMax - mercatorExtent.XMin;
        var spanY = mercatorExtent.YMax - mercatorExtent.YMin;
        if (spanX <= 0d || spanY <= 0d)
        {
            return null;
        }

        using var sourceBitmap = SKBitmap.FromImage(mercatorImage);
        var sourcePixels = sourceBitmap.GetPixelSpan();
        var sampleGrid = new PixelSampleGrid
        {
            Width = sourceBitmap.Width,
            Height = sourceBitmap.Height,
            RowBytes = sourceBitmap.RowBytes,
            Extent = mercatorExtent,
        };
        var outputBytes = new byte[checked(grid.OutputWidth * grid.OutputHeight * 4)];
        WarpPixels(sourcePixels, outputBytes, (sampleGrid, grid));

        var info = new SKImageInfo(grid.OutputWidth, grid.OutputHeight, sourceBitmap.ColorType, sourceBitmap.AlphaType);
        using var outputImage = SKImage.FromPixelCopy(info, outputBytes);
        using var encoded = outputImage.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static void WarpPixels(
        ReadOnlySpan<byte> sourcePixels,
        byte[] outputBytes,
        (PixelSampleGrid Source, ProjectedWarpGrid Grid) warp)
    {
        var grid = warp.Grid;
        var exact = grid.Cols == grid.OutputWidth && grid.Rows == grid.OutputHeight;
        var scaleC = grid.OutputWidth > 1 ? (double)(grid.Cols - 1) / (grid.OutputWidth - 1) : 0d;
        var scaleR = grid.OutputHeight > 1 ? (double)(grid.Rows - 1) / (grid.OutputHeight - 1) : 0d;
        var spanX = warp.Source.Extent.XMax - warp.Source.Extent.XMin;
        var spanY = warp.Source.Extent.YMax - warp.Source.Extent.YMin;

        for (var py = 0; py < grid.OutputHeight; py++)
        {
            var rowBase = py * grid.OutputWidth * 4;
            for (var px = 0; px < grid.OutputWidth; px++)
            {
                var (mx, my) = exact
                    ? (grid.ControlX[(py * grid.Cols) + px], grid.ControlY[(py * grid.Cols) + px])
                    : InterpolateControlPoint(grid, (px * scaleC, py * scaleR));
                if (!double.IsFinite(mx) || !double.IsFinite(my))
                {
                    continue;
                }

                var fx = (((mx - warp.Source.Extent.XMin) / spanX) * warp.Source.Width) - 0.5;
                var fy = (((warp.Source.Extent.YMax - my) / spanY) * warp.Source.Height) - 0.5;
                SampleBilinearRgba(sourcePixels, (warp.Source, fx, fy), outputBytes.AsSpan(rowBase + (px * 4), 4));
            }
        }
    }

    private static (double Mx, double My) InterpolateControlPoint(
        ProjectedWarpGrid grid,
        (double C, double R) position)
    {
        var c0 = Math.Clamp((int)Math.Floor(position.C), 0, grid.Cols - 1);
        var r0 = Math.Clamp((int)Math.Floor(position.R), 0, grid.Rows - 1);
        var c1 = Math.Min(c0 + 1, grid.Cols - 1);
        var r1 = Math.Min(r0 + 1, grid.Rows - 1);
        var fc = position.C - c0;
        var fr = position.R - r0;

        var i00 = (r0 * grid.Cols) + c0;
        var i10 = (r0 * grid.Cols) + c1;
        var i01 = (r1 * grid.Cols) + c0;
        var i11 = (r1 * grid.Cols) + c1;
        var w00 = (1d - fc) * (1d - fr);
        var w10 = fc * (1d - fr);
        var w01 = (1d - fc) * fr;
        var w11 = fc * fr;

        var x00 = grid.ControlX[i00];
        var x10 = UnwrapRelativeX(grid.ControlX[i10], x00);
        var x01 = UnwrapRelativeX(grid.ControlX[i01], x00);
        var x11 = UnwrapRelativeX(grid.ControlX[i11], x00);
        var mx = WrapMercatorX((w00 * x00) + (w10 * x10) + (w01 * x01) + (w11 * x11));
        var my = (w00 * grid.ControlY[i00]) + (w10 * grid.ControlY[i10])
            + (w01 * grid.ControlY[i01]) + (w11 * grid.ControlY[i11]);
        return (mx, my);
    }

    private static double UnwrapRelativeX(double value, double anchor)
    {
        var delta = value - anchor;
        return delta > HalfMercatorWorld
            ? value - CogWorldSpan
            : delta < -HalfMercatorWorld ? value + CogWorldSpan : value;
    }

    private static double WrapMercatorX(double value)
        => value > HalfMercatorWorld
            ? value - CogWorldSpan
            : value < -HalfMercatorWorld ? value + CogWorldSpan : value;

    private static void SampleBilinearRgba(
        ReadOnlySpan<byte> sourcePixels,
        (PixelSampleGrid Source, double Fx, double Fy) sample,
        Span<byte> target)
    {
        var source = sample.Source;
        if (sample.Fx < -0.5 || sample.Fx > source.Width - 0.5
            || sample.Fy < -0.5 || sample.Fy > source.Height - 0.5)
        {
            return;
        }

        var clampedX = Math.Clamp(sample.Fx, 0d, source.Width - 1d);
        var clampedY = Math.Clamp(sample.Fy, 0d, source.Height - 1d);
        var x0 = (int)Math.Floor(clampedX);
        var y0 = (int)Math.Floor(clampedY);
        var x1 = Math.Min(x0 + 1, source.Width - 1);
        var y1 = Math.Min(y0 + 1, source.Height - 1);
        var wx = clampedX - x0;
        var wy = clampedY - y0;

        var p00 = (y0 * source.RowBytes) + (x0 * 4);
        var p10 = (y0 * source.RowBytes) + (x1 * 4);
        var p01 = (y1 * source.RowBytes) + (x0 * 4);
        var p11 = (y1 * source.RowBytes) + (x1 * 4);
        var w00 = (1d - wx) * (1d - wy);
        var w10 = wx * (1d - wy);
        var w01 = (1d - wx) * wy;
        var w11 = wx * wy;

        for (var ch = 0; ch < 4; ch++)
        {
            var value = (w00 * sourcePixels[p00 + ch])
                + (w10 * sourcePixels[p10 + ch])
                + (w01 * sourcePixels[p01 + ch])
                + (w11 * sourcePixels[p11 + ch]);
            target[ch] = (byte)Math.Clamp((int)Math.Round(value), 0, 255);
        }
    }
}
