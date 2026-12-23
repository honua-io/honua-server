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
        const int side = columns * spacing;
        using var surfaces = new SurfacePair(new SKSizeI(side, 8 * spacing), SKColors.Transparent);
        for (var y = 0; y < phases; y++)
        {
            var points = Enumerable.Range(0, phases).Select(x => new SKPoint(
                x % columns * spacing + 6 + x / (float)phases,
                x / columns * spacing + 6 + y / (float)phases)).ToArray();
            surfaces.AssertSameAfterDrawing(points, new ResolvedCircleStyle { Radius = radius, FillColor = Color });
        }
    }

    [UnitTheory]
    [InlineData(1, "#FFFFFFFF")]
    [InlineData(2, "#00000000")]
    [InlineData(3, "#00000000")]
    [InlineData(3, "#FFFFFFFF")]
    [InlineData(3, "#80402010")]
    [InlineData(4, "#00000000")]
    public void TryDraw_OverlappingAndClippedCircles_MatchesSkia(int radius, string background)
    {
        using var surfaces = new SurfacePair(new SKSizeI(257, 131), SKColor.Parse(background));
        var random = new Random(radius);
        var points = Enumerable.Range(0, 20_000).Select(_ => new SKPoint(
            (float)(random.NextDouble() * 275 - 9), (float)(random.NextDouble() * 149 - 9))).ToArray();
        for (var count = 6; count <= points.Length; count *= 5)
        {
            surfaces.AssertSameAfterDrawing(points[..count], new ResolvedCircleStyle { Radius = radius, FillColor = Color });
        }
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
            surfaces.AssertSameAfterDrawing([.. rounded[start..(start + 100)]], new ResolvedCircleStyle { Radius = radius, FillColor = Color });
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
            surfaces.AssertSameAfterDrawing(points, new ResolvedCircleStyle { Radius = 3, FillColor = fill });
        }
    }

    [UnitTest]
    public void TryDraw_SurfaceWithSnapshot_LeavesSnapshotUnchanged()
    {
        using var surfaces = new SurfacePair(new SKSizeI(64, 64), SKColors.White);
        using var snapshot = surfaces.Actual.Snapshot();
        using var before = SKBitmap.FromImage(snapshot);

        OpaqueCirclePainter.TryDraw(surfaces.Actual.Canvas, [new SKPoint(20, 20), new SKPoint(40, 40)],
            new ResolvedCircleStyle { Radius = 3, FillColor = Color }).Should().BeTrue();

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

        OpaqueCirclePainter.TryDraw(surface.Canvas, [new SKPoint(20, 20)], style).Should().BeFalse();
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

        OpaqueCirclePainter.TryDraw(bgra.Canvas, points, style).Should().BeFalse();
        OpaqueCirclePainter.TryDraw(layered.Canvas, points, style).Should().BeFalse();
        OpaqueCirclePainter.TryDraw(clipped.Canvas, points, style).Should().BeFalse();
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

        internal void AssertSameAfterDrawing(SKPoint[] points, ResolvedCircleStyle style)
        {
            _expected.Canvas.Clear(_background);
            Actual.Canvas.Clear(_background);
            using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(style.FillColor, style.Radius * 2);
            _expected.Canvas.DrawPoints(SKPointMode.Points, points, paint);

            OpaqueCirclePainter.TryDraw(Actual.Canvas, points, style).Should().BeTrue();

            using var expected = _expected.PeekPixels();
            using var actual = Actual.PeekPixels();
            Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()));
        }

        public void Dispose()
        {
            _expected.Dispose();
            Actual.Dispose();
        }
    }
}
