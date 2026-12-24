// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public class OpaqueCirclePainterTests
{
    private static readonly SKColor Color = new(45, 105, 165);

    [UnitTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TryDraw_EverySubpixelPhase_MatchesSkia(int radius)
    {
        const int phases = 256;
        const int columns = 32;
        const int spacing = 12;
        const int width = columns * spacing + 4;
        using var surfaces = new SurfacePair(new SKSizeI(width, 8 * spacing), SKColors.Transparent);
        for (var y = 0; y < phases; y++)
        {
            var points = Enumerable.Range(0, phases).Select(x => new SKPoint(
                x % columns * spacing + 6 + x / (float)phases,
                x / columns * spacing + 6 + y / (float)phases)).ToArray();
            surfaces.AssertSameAfterDrawing(points, new ResolvedCircleStyle { Radius = radius, FillColor = Color })
                .Should().Be(points.Length - 1, "only the first circle needs a native draw");
        }
    }

    public static IEnumerable<object[]> OverlapCases =>
        from radius in new[] { 1, 2, 3, 4 }
        from fill in new[] { "#2D69A5", "#000000", "#FFFFFF" }
        from background in new[] { "#00000000", "#80402010", "#01FFFFFF", "#FF000000", "#FFFFFFFF", "#FFC08040" }
        select new object[] { radius, fill, background };

    [UnitTheory]
    [MemberData(nameof(OverlapCases))]
    public void TryDraw_OverlappingAndClippedCircles_MatchesSkia(int radius, string fill, string background)
    {
        using var surfaces = new SurfacePair(new SKSizeI(257, 131), SKColor.Parse(background));
        var random = new Random(radius);
        var points = Enumerable.Range(0, 20_000).Select(_ => new SKPoint(
            (float)(random.NextDouble() * 275 - 9), (float)(random.NextDouble() * 149 - 9))).ToArray();
        for (var count = 30; count <= points.Length; count *= 5)
        {
            surfaces.AssertSameAfterDrawing(points[..count], new ResolvedCircleStyle { Radius = radius, FillColor = SKColor.Parse(fill) })
                .Should().BeGreaterThan(count / 2);
        }
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TryDraw_CirclesThatTouchTopAndBottom_MatchesSkia(int radius)
    {
        const int height = 40;
        using var surfaces = new SurfacePair(new SKSizeI(256, height), SKColors.Transparent);
        SKPoint[] points = [.. Enumerable.Range(0, 80).Select(i =>
            new SKPoint(8 + i * 3 + i / 256f, i % 2 == 0 ? radius : height - radius))];

        surfaces.AssertSameAfterDrawing(points, new ResolvedCircleStyle { Radius = radius, FillColor = Color })
            .Should().Be(points.Length - 1);
    }

    [UnitTheory]
    [InlineData(1, 4)]
    [InlineData(2, 8)]
    [InlineData(3, 8)]
    [InlineData(4, 12)]
    public void TryDraw_ImageNarrowerThanBlendWindow_LeavesCirclesToSkia(int radius, int window)
    {
        SKPoint[] points = [.. Enumerable.Range(0, 20).Select(i => new SKPoint(radius + 1, radius + i))];
        var style = new ResolvedCircleStyle { Radius = radius, FillColor = Color };
        using var narrow = new SurfacePair(new SKSizeI(window - 1, 40), SKColors.Transparent);
        using var exact = new SurfacePair(new SKSizeI(window, 40), SKColors.Transparent);

        narrow.AssertSameAfterDrawing(points, style).Should().Be(0);
        exact.AssertSameAfterDrawing(points, style).Should().Be(points.Length - 1);
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public void TryDraw_CentersThatRoundAtTheirExtremes_MatchesSkia(int radius)
    {
        using var surfaces = new SurfacePair(new SKSizeI(613, 407), SKColors.Transparent);
        var random = new Random(radius);
        var rounded = new List<SKPoint>();
        while (rounded.Count < 4_000)
        {
            var point = new SKPoint((float)(random.NextDouble() * 613), (float)(random.NextDouble() * 407));
            var x = (int)(point.X * 256);
            if ((int)((point.X - radius) * 256) != x - radius * 256 || (int)((point.X + radius) * 256) != x + radius * 256)
            {
                rounded.Add(point);
            }
        }

        for (var start = 0; start < rounded.Count; start += 100)
        {
            surfaces.AssertSameAfterDrawing([.. rounded[start..(start + 100)]], new ResolvedCircleStyle { Radius = radius, FillColor = Color })
                .Should().Be(0);
        }
    }

    [UnitTheory]
    [InlineData(5)]
    [InlineData(17)]
    [InlineData(47)]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(9000)]
    public void PointDrawBatch_SurfaceAndBitmapCanvases_DrawSamePixels(int count)
    {
        // A canvas over a bitmap has no surface to paint into, so Skia draws every circle.
        using var surface = SKSurface.Create(new SKImageInfo(613, 407, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var bitmap = new SKBitmap(new SKImageInfo(613, 407, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        using var batch = new PointDrawBatch(count, static (x, y) => new SKPoint((float)x, (float)y));
        var style = new ResolvedCircleStyle { Radius = 3, FillColor = Color };
        var random = new Random(count);
        for (var page = 0; page < 20; page++)
        {
            var points = Enumerable.Range(0, count).Select(_ => new SKPoint(
                (float)(random.NextDouble() * 620 - 3), (float)(random.NextDouble() * 414 - 3))).ToArray();
            foreach (var target in new[] { canvas, surface.Canvas })
            {
                target.Clear(SKColors.Transparent);
                Array.ForEach(points, point => batch.AddPoint(point.X, point.Y));
                batch.DrawCircles(target, count, style);
                PointDrawBatch.DrawProjectedCircles(target, points[..(count / 2)], style);
            }

            using var actual = surface.PeekPixels();
            Assert.True(bitmap.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()));
        }
    }

    [UnitTest]
    public void TryDraw_EveryChannelValue_MatchesSkiaBlending()
    {
        using var surfaces = new SurfacePair(new SKSizeI(64, 64), SKColors.Transparent);
        var points = Enumerable.Range(0, 300).Select(i => new SKPoint(i * 17.317f % 64, i * 5.713f % 64)).ToArray();
        for (var value = 0; value < 256; value++)
        {
            var fill = new SKColor((byte)value, (byte)(255 - value), (byte)(value * 7));
            surfaces.AssertSameAfterDrawing(points, new ResolvedCircleStyle { Radius = 3, FillColor = fill })
                .Should().BeGreaterThan(points.Length / 2);
        }
    }

    [UnitTheory]
    [InlineData(10, 20)]
    [InlineData(-100, -100)]
    [InlineData(-1, 300)]
    public void TryDraw_SurfaceWithSnapshot_LeavesSnapshotUnchanged(float firstX, float firstY)
    {
        using var surfaces = new SurfacePair(new SKSizeI(64, 64), SKColors.White);
        using var snapshot = surfaces.Actual.Snapshot();
        using var before = SKBitmap.FromImage(snapshot);

        OpaqueCirclePainter.TryDraw(surfaces.Actual.Canvas, [new SKPoint(firstX, firstY), new SKPoint(40, 40), new SKPoint(50, 20)],
            new ResolvedCircleStyle { Radius = 3, FillColor = Color }).Should().BePositive();

        using var after = SKBitmap.FromImage(snapshot);
        Assert.Equal(before.Pixels, after.Pixels);
    }

    [UnitTheory]
    [InlineData(3f, 254, 1f)]
    [InlineData(2.5f, 255, 1f)]
    [InlineData(5f, 255, 1f)]
    [InlineData(3f, 255, 2f)]
    public void TryDraw_UnsupportedSymbolOrScale_LeavesCanvasToSkia(float radius, byte alpha, float scale)
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Scale(scale);
        var style = new ResolvedCircleStyle { Radius = radius, FillColor = Color.WithAlpha(alpha) };

        OpaqueCirclePainter.TryDraw(surface.Canvas, [new SKPoint(20, 20)], style).Should().BeNull();
    }

    [UnitTest]
    public void TryDraw_LayerClipOrOtherPixelFormat_LeavesCanvasToSkia()
    {
        var style = new ResolvedCircleStyle { Radius = 3, FillColor = Color };
        SKPoint[] points = [new(20, 20)];
        using var bgra = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var layered = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var clipped = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        layered.Canvas.SaveLayer();
        clipped.Canvas.ClipRect(new SKRect(0, 0, 32, 64));

        OpaqueCirclePainter.TryDraw(bgra.Canvas, points, style).Should().BeNull();
        OpaqueCirclePainter.TryDraw(layered.Canvas, points, style).Should().BeNull();
        OpaqueCirclePainter.TryDraw(clipped.Canvas, points, style).Should().BeNull();
    }

    [UnitTheory]
    [InlineData(8191, 16)]
    [InlineData(16, 8191)]
    public void TryDraw_LargestImageThatSkiaDrawsWhole_PaintsCircles(int width, int height)
    {
        SKPoint[] points = [new(8, 8), new(8, 7)];
        using var surfaces = new SurfacePair(new SKSizeI(width, height), SKColors.Transparent);

        surfaces.AssertSameAfterDrawing(points, new ResolvedCircleStyle { Radius = 3, FillColor = Color }).Should().Be(1);
    }

    [UnitTheory]
    [InlineData(8192, 16)]
    [InlineData(16, 8192)]
    public void TryDraw_ImageThatSkiaDrawsInTiles_LeavesCanvasToSkia(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));

        OpaqueCirclePainter.TryDraw(surface.Canvas, [new SKPoint(8, 8)], new ResolvedCircleStyle { Radius = 3, FillColor = Color })
            .Should().BeNull();
    }

    private sealed class SurfacePair : IDisposable
    {
        private readonly SKSurface _expected;
        private readonly SKColor _background;

        internal SurfacePair(SKSizeI size, SKColor background)
        {
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            _expected = SKSurface.Create(info);
            Actual = SKSurface.Create(info);
            _background = background;
        }

        internal SKSurface Actual { get; }

        internal int AssertSameAfterDrawing(SKPoint[] points, ResolvedCircleStyle style)
        {
            _expected.Canvas.Clear(_background);
            Actual.Canvas.Clear(_background);
            using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(style.FillColor, style.Radius * 2);
            _expected.Canvas.DrawPoints(SKPointMode.Points, points, paint);

            var painted = OpaqueCirclePainter.TryDraw(Actual.Canvas, points, style);

            using var expected = _expected.PeekPixels();
            using var actual = Actual.PeekPixels();
            Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()));
            Assert.NotNull(painted);
            return painted.Value;
        }

        public void Dispose()
        {
            _expected.Dispose();
            Actual.Dispose();
        }
    }
}
