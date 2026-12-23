// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

// Skia sets up a path, its edges and a blend pipeline again for every circle. Paint small opaque
// circles straight into the surface with the coverage and blend arithmetic of SKCanvas.DrawPoints.
internal readonly ref struct OpaqueCirclePainter
{
    private const int LanesPerBlend = 4;
    private static readonly Lazy<CircleCoverageTable?>[] Tables = [.. Enumerable.Range(1, CircleCoverageTable.MaxRadius)
        .Select(static radius => new Lazy<CircleCoverageTable?>(() => BuildVerified(radius)))];

    private readonly CircleCoverageTable _table;
    private readonly Span<uint> _pixels;
    private readonly SKSizeI _size;
    private readonly Vector128<ushort> _color;

    private OpaqueCirclePainter(CircleCoverageTable table, SKPixmap pixmap, SKColor color)
    {
        _table = table;
        _pixels = pixmap.GetPixelSpan<uint>();
        _size = pixmap.Size;
        _color = Vector128.Create((ushort)color.Red, color.Green, color.Blue, 255, color.Red, color.Green, color.Blue, 255);
    }

    // One more pixel on each side than the diameter, rounded up to whole blends.
    private int WindowWidth => (2 * _table.Radius + 2 + LanesPerBlend - 1) / LanesPerBlend * LanesPerBlend;

    internal static bool TryDraw(SKCanvas canvas, ReadOnlySpan<SKPoint> points, ResolvedCircleStyle style)
        => points.Length > 0 && CanPaint(style) && Tables[(int)style.Radius - 1].Value is { } table &&
            TryDraw(canvas, points, (table, style.FillColor));

    private static bool TryDraw(SKCanvas canvas, ReadOnlySpan<SKPoint> points, (CircleCoverageTable Table, SKColor Color) symbol)
    {
        if (canvas.SaveCount != 1 || !canvas.TotalMatrix.IsIdentity || !canvas.IsClipRect || canvas.Surface is not { } surface)
        {
            return false;
        }

        using var probe = surface.PeekPixels();
        if (probe is null || !HasSupportedLayout(probe.Info, probe.RowBytes) || canvas.DeviceClipBounds != probe.Rect)
        {
            return false;
        }

        // A native draw detaches the surface from any earlier snapshot before its pixels are written directly.
        using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(symbol.Color, symbol.Table.Radius * 2);
        var single = new[] { points[0] };
        canvas.DrawPoints(SKPointMode.Points, single, paint);
        using var pixmap = surface.PeekPixels();
        var painter = new OpaqueCirclePainter(symbol.Table, pixmap, symbol.Color);
        foreach (var point in points[1..])
        {
            if (!painter.TryPaint(point))
            {
                single[0] = point;
                canvas.DrawPoints(SKPointMode.Points, single, paint);
            }
        }

        return true;
    }

    private static bool CanPaint(ResolvedCircleStyle style) =>
        style.FillColor.Alpha == byte.MaxValue && (style.StrokeColor is null || style.StrokeWidth <= 0) &&
        style.Radius is >= 1 and <= CircleCoverageTable.MaxRadius && float.IsInteger(style.Radius);

    private static bool HasSupportedLayout(SKImageInfo info, int rowBytes) =>
        BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && info.ColorType == SKColorType.Rgba8888 &&
        info.AlphaType == SKAlphaType.Premul && info.ColorSpace is null && rowBytes == info.RowBytes;

    // Skia clips the path itself when a circle crosses the image edge. Leave those circles to it.
    private bool TryPaint(SKPoint center)
    {
        var radius = _table.Radius;
        if (!(center.X - radius >= 0 && center.X + radius <= _size.Width &&
              center.Y - radius >= 0 && center.Y + radius <= _size.Height) ||
            !TryToUnits(center.X, out var x) || !TryToUnits(center.Y, out var y))
        {
            return false;
        }

        var left = (x / CircleCoverageTable.UnitsPerPixel) - radius - 1;
        if (left < 0 || left + WindowWidth > _size.Width)
        {
            return false;
        }

        PaintRows(left, (x - left * CircleCoverageTable.UnitsPerPixel, y - radius * CircleCoverageTable.UnitsPerPixel));
        return true;
    }

    // Skia truncates both extremes separately. Rounding in single precision can move one of them.
    private bool TryToUnits(float center, out int units)
    {
        const float scale = CircleCoverageTable.UnitsPerPixel;
        var radius = _table.Radius;
        units = (int)(center * scale);
        return units - (int)((center - radius) * scale) == radius * CircleCoverageTable.UnitsPerPixel &&
            (int)((center + radius) * scale) - units == radius * CircleCoverageTable.UnitsPerPixel;
    }

    private void PaintRows(int left, (int CenterX, int Top) units)
    {
        var edges = _table.Edges(units.Top % CircleCoverageTable.UnitsPerSample);
        var row = CircleCoverageTable.RoundToSample(units.Top);
        // The tables hold 16.16 sample positions. Add half a sample to round them.
        var offset = (units.CenterX << 10) + (1 << 15);
        var coverage = Vector128<byte>.Zero;
        foreach (var (leftEdge, rightEdge) in edges)
        {
            var start = (leftEdge + offset) >> 16;
            var end = (rightEdge + offset) >> 16;
            var sample = row % CircleCoverageTable.SamplesPerPixel;
            coverage = Vector128.AddSaturate(coverage, SampleRowCoverage.Between(Math.Min(start, end), Math.Max(start, end), sample));
            row++;
            if (sample == CircleCoverageTable.SamplesPerPixel - 1)
            {
                Blend(row / CircleCoverageTable.SamplesPerPixel - 1, left, coverage);
                coverage = Vector128<byte>.Zero;
            }
        }

        if (row % CircleCoverageTable.SamplesPerPixel != 0)
        {
            Blend(row / CircleCoverageTable.SamplesPerPixel, left, coverage);
        }
    }

    private void Blend(int y, int left, Vector128<byte> coverage)
    {
        var target = _pixels.Slice(y * _size.Width + left, WindowWidth);
        var lanes = Vector128.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3);
        for (var x = 0; x < target.Length; x += LanesPerBlend)
        {
            var alpha = Vector128.Shuffle(coverage, lanes);
            lanes += Vector128.Create((byte)LanesPerBlend);
            if (alpha == Vector128<byte>.Zero)
            {
                continue;
            }

            var pixels = MemoryMarshal.AsBytes(target.Slice(x, LanesPerBlend));
            var background = Vector128.Create<byte>(pixels);
            Vector128.Narrow(
                Mix(Vector128.WidenLower(background), Vector128.WidenLower(alpha)),
                Mix(Vector128.WidenUpper(background), Vector128.WidenUpper(alpha))).CopyTo(pixels);
        }
    }

    private Vector128<ushort> Mix(Vector128<ushort> background, Vector128<ushort> alpha)
    {
        var full = Vector128.Create((ushort)byte.MaxValue);
        return (_color * alpha + background * (full - alpha) + full) >>> 8;
    }

    // Another Skia build or processor can round differently. Compare overlapping circles
    // with the installed library once, and leave drawing to Skia if any pixel differs.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code",
        Justification = "SkiaSharp native factories can return null on allocation failure despite managed annotations.")]
    private static CircleCoverageTable? BuildVerified(int radius)
    {
        const int side = 128;
        var table = new CircleCoverageTable(radius);
        var color = new SKColor(45, 105, 165);
        var points = new SKPoint[512];
        for (var i = 0; i < points.Length; i++)
        {
            points[i] = new SKPoint(i * 37.61803f % side, i * 11.41421f % side);
        }

        var info = new SKImageInfo(side, side, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var expected = SKSurface.Create(info);
        using var actual = SKSurface.Create(info);
        if (expected is null || actual is null || !TryDraw(actual.Canvas, points, (table, color)))
        {
            return null;
        }

        using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(color, radius * 2);
        expected.Canvas.DrawPoints(SKPointMode.Points, points, paint);
        using var expectedPixels = expected.PeekPixels();
        using var actualPixels = actual.PeekPixels();
        return expectedPixels.GetPixelSpan().SequenceEqual(actualPixels.GetPixelSpan()) ? table : null;
    }
}
