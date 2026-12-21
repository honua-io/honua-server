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
    public void Quantize_AlternatingAndConcurrentMaps_KeepColorsAndIndicesIsolated()
    {
        static void CheckMap(int iteration)
        {
            var red = (byte)(iteration % 15 + 1);
            var repeatRed = iteration % 2 == 0;
            byte[] pixels = [red, 0, 0, 255, 0, 0, 255, 128, 0, 0, 0, 0, 0, 0, 0, 0];
            pixels.AsSpan(repeatRed ? 0 : 4, 4).CopyTo(pixels.AsSpan(12));

            var (palette, indices) = Png8PopularityQuantizer.Quantize(pixels, new byte[4]);

            var redColor = 0xff000000u | red;
            const uint BlueColor = 0x80ff0000u;
            palette.Should().Equal(0u, repeatRed ? redColor : BlueColor, repeatRed ? BlueColor : redColor);
            indices.Should().Equal(repeatRed ? (byte)1 : (byte)2, repeatRed ? (byte)2 : (byte)1, 0, 1);
        }

        CheckMap(0);
        CheckMap(1);
        CheckMap(2);
        Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 4 }, CheckMap);
    }

    [UnitTest]
    public void Quantize_TiedBins_UsesIndex255AndReservesZeroForTransparency()
    {
        var pixels = new byte[257 * 4];
        for (var i = 0; i < 256; i++)
        {
            pixels[i * 4] = (byte)((i >> 4) * 16);
            pixels[i * 4 + 1] = (byte)((i & 15) * 16);
            pixels[i * 4 + 3] = 255;
        }

        var (palette, indices) = Png8PopularityQuantizer.Quantize(pixels, new byte[257]);

        palette.Should().HaveCount(256);
        palette[255].Should().Be(0xff00e0f0u);
        indices[254].Should().Be(255);
        indices[255].Should().Be(240); // The two nearest colors tie, so the earlier one wins.
        indices[256].Should().Be(0);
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
