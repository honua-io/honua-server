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

    // Skia draws a larger image in tiles and clips each circle at the tile edges.
    private const int MaxUntiledSide = 8191;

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

    // Returns the number of circles painted without a native call, or null when the caller has to draw them all.
    internal static int? TryDraw(SKCanvas canvas, ReadOnlySpan<SKPoint> points, ResolvedCircleStyle style)
        => TryDraw(canvas, points, (VerifiedCircleTables.Shared, style));

    internal static int? TryDraw(
        SKCanvas canvas, ReadOnlySpan<SKPoint> points, (VerifiedCircleTables Tables, ResolvedCircleStyle Style) symbol)
        => points.Length > 0 && CanPaint(symbol.Style) && symbol.Tables.ForRadius((int)symbol.Style.Radius) is { } table
            ? TryDraw(canvas, points, (table, symbol.Style.FillColor))
            : null;

    private static int? TryDraw(SKCanvas canvas, ReadOnlySpan<SKPoint> points, (CircleCoverageTable Table, SKColor Color) symbol)
    {
        if (canvas.SaveCount != 1 || !canvas.TotalMatrix.IsIdentity || !canvas.IsClipRect || canvas.Surface is not { } surface)
        {
            return null;
        }

        using var probe = surface.PeekPixels();
        if (probe is null || !HasSupportedLayout(probe.Info, probe.RowBytes) || canvas.DeviceClipBounds != probe.Rect)
        {
            return null;
        }

        var visible = SkipInvisible(canvas, points, symbol.Table.Radius);
        return visible.IsEmpty ? 0 : DrawVisible((canvas, surface), visible, symbol);
    }

    private static ReadOnlySpan<SKPoint> SkipInvisible(SKCanvas canvas, ReadOnlySpan<SKPoint> points, int radius)
    {
        while (!points.IsEmpty && canvas.QuickReject(new SKRect(
            points[0].X - radius, points[0].Y - radius, points[0].X + radius, points[0].Y + radius)))
        {
            points = points[1..];
        }

        return points;
    }

    // A native draw detaches the surface from earlier snapshots before its pixels are written directly.
    // Skia skips that step for a circle outside the canvas, so the first point has to be a visible one.
    private static int DrawVisible(
        (SKCanvas Canvas, SKSurface Surface) target, ReadOnlySpan<SKPoint> points, (CircleCoverageTable Table, SKColor Color) symbol)
    {
        using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(symbol.Color, symbol.Table.Radius * 2);
        var single = new[] { points[0] };
        target.Canvas.DrawPoints(SKPointMode.Points, single, paint);
        using var pixmap = target.Surface.PeekPixels();
        var painter = new OpaqueCirclePainter(symbol.Table, pixmap, symbol.Color);
        var painted = 0;
        foreach (var point in points[1..])
        {
            if (painter.TryPaint(point))
            {
                painted++;
                continue;
            }

            single[0] = point;
            target.Canvas.DrawPoints(SKPointMode.Points, single, paint);
        }

        return painted;
    }

    private static bool CanPaint(ResolvedCircleStyle style) =>
        BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated &&
        style.FillColor.Alpha == byte.MaxValue && (style.StrokeColor is null || style.StrokeWidth <= 0) &&
        style.Radius is >= 1 and <= CircleCoverageTable.MaxRadius && float.IsInteger(style.Radius);

    private static bool HasSupportedLayout(SKImageInfo info, int rowBytes) =>
        info.ColorType == SKColorType.Rgba8888 && info.AlphaType == SKAlphaType.Premul && info.ColorSpace is null &&
        rowBytes == info.RowBytes && info.Width <= MaxUntiledSide && info.Height <= MaxUntiledSide;

    // Skia clips the path itself when a circle crosses the image edge. Leave those circles to it.
    private bool TryPaint(SKPoint center)
    {
        var radius = _table.Radius;
        if (!(center.X - radius >= 0 && center.X + radius <= _size.Width &&
              center.Y - radius >= 0 && center.Y + radius <= _size.Height) ||
            ToUnits(center.X) is not { } x || ToUnits(center.Y) is not { } y)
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

    // Skia truncates both extremes separately. Rounding in single precision can move one of them,
    // and then the table does not describe the circle.
    private int? ToUnits(float center)
    {
        const float scale = CircleCoverageTable.UnitsPerPixel;
        var radius = _table.Radius;
        var units = (int)(center * scale);
        return units - (int)((center - radius) * scale) == radius * CircleCoverageTable.UnitsPerPixel &&
            (int)((center + radius) * scale) - units == radius * CircleCoverageTable.UnitsPerPixel
                ? units
                : null;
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

    // Skia blends black, white and other colors in separate stages. Drawing them over each
    // other also covers empty, translucent and opaque backgrounds.
    internal static bool MatchesSkia(CircleCoverageTable table)
    {
        const int side = 128;
        var points = new SKPoint[512];
        for (var i = 0; i < points.Length; i++)
        {
            points[i] = new SKPoint(i * 37.61803f % side, i * 11.41421f % side);
        }

        var info = new SKImageInfo(side, side, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var expected = CreateSurface(info);
        using var actual = CreateSurface(info);
        using var expectedPixels = expected.PeekPixels();
        using var actualPixels = actual.PeekPixels();
        foreach (var color in (ReadOnlySpan<SKColor>)[new(45, 105, 165), SKColors.Black, SKColors.White])
        {
            using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(color, table.Radius * 2);
            expected.Canvas.DrawPoints(SKPointMode.Points, points, paint);
            if (TryDraw(actual.Canvas, points, (table, color)) is not > 0 ||
                !expectedPixels.GetPixelSpan().SequenceEqual(actualPixels.GetPixelSpan()))
            {
                return false;
            }
        }

        return true;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code",
        Justification = "SkiaSharp native factories can return null on allocation failure despite managed annotations.")]
    private static SKSurface CreateSurface(SKImageInfo info) =>
        SKSurface.Create(info) ?? throw new InvalidOperationException("Skia could not allocate a surface to verify circles.");
}
