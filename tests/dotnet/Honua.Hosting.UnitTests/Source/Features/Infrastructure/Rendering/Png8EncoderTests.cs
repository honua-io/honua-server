// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public sealed class Png8EncoderTests
{
    [UnitTest]
    public void Encode_ExactPalette_DoesNotAllocateAManagedRgbaFrame()
    {
        var info = new SKImageInfo(257, 256, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.SteelBlue);
        _ = Png8Encoder.Encode(surface);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var png = Png8Encoder.Encode(surface);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        png[25].Should().Be(3);
        allocated.Should().BeLessThan(info.RowBytes * info.Height, "a flat map needs only indices and PNG buffers");
    }

    [UnitTest]
    public void Encode_Exactly256Colors_MatchesStraightRgbaAcrossRows()
    {
        var info = new SKImageInfo(17, 17, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint();
        for (var i = 0; i < info.Width * info.Height; i++)
        {
            paint.Color = new SKColor(203, 37, 119, (byte)(i % 256));
            surface.Canvas.DrawRect(i % info.Width, i / info.Width, 1, 1, paint);
        }

        var straight = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var snapshot = surface.Snapshot();
        using var expected = new SKBitmap(straight);
        snapshot.ReadPixels(straight, expected.GetPixels(), straight.RowBytes, 0, 0).Should().BeTrue();
        using var actual = SKBitmap.Decode(Png8Encoder.Encode(surface), straight);
        actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()).Should().BeTrue();
    }

    [UnitTest]
    public void Encode_OverflowPalette_PreservesBinMeansAndLastTranslucentPixel()
    {
        var info = new SKImageInfo(17, 17, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint();
        for (var red = 0; red < 256; red++)
        {
            paint.Color = new SKColor((byte)red, 0, 0);
            surface.Canvas.DrawRect(red % info.Width, red / info.Width, 1, 1, paint);
        }

        paint.Color = SKColors.Magenta.WithAlpha(128);
        surface.Canvas.DrawRect(info.Width - 1, info.Height - 1, 1, 1, paint);

        using var actual = SKBitmap.Decode(Png8Encoder.Encode(surface), info.WithAlphaType(SKAlphaType.Unpremul));
        for (var red = 0; red < 256; red++)
        {
            // Each group of 16 consecutive reds rounds up to the middle of its bin.
            var mean = (byte)((red / 16 * 16) + 8);
            actual.GetPixel(red % info.Width, red / info.Width).Should().Be(new SKColor(mean, 0, 0));
        }

        actual.GetPixel(0, info.Height - 1).Alpha.Should().Be(0);
        actual.GetPixel(info.Width - 1, info.Height - 1).Should().Be(paint.Color);
    }
}
