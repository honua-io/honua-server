// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public class SparsePngEncoderTests
{
    [UnitTest]
    public void TryEncode_SparseColors_AllocatesOneOwnedPng()
    {
        var info = new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        using var pixels = surface.PeekPixels();
        var rgba = pixels.GetPixelSpan<uint>();
        var random = new Random(42);
        for (var i = 127; i < rgba.Length; i += 128)
        {
            rgba[i] = 0xff000000u | (uint)random.Next(1 << 24);
        }

        var first = SparsePngEncoder.TryEncode(pixels)!;
        first[0] = 0;
        var (png, allocated) = EncodeWithLeastAllocation(pixels);

        first[0].Should().Be(0, "a later encode must not overwrite an earlier response");
        png[0].Should().Be(0x89);
        png.AsSpan()[^8..^4].SequenceEqual("IEND"u8).Should().BeTrue("the response ends at the IEND checksum");
        allocated.Should().BeLessThan(png.Length * 2L, "the encoded response should not be copied into a second array");
    }

    [UnitTest]
    public void TryEncode_RepeatedTransparentMaps_OnlyCopiesTheOutput()
    {
        var info = new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        using var pixels = surface.PeekPixels();
        var first = SparsePngEncoder.TryEncode(pixels)!;
        first[0] = 0;

        var (second, allocated) = EncodeWithLeastAllocation(pixels);
        second[0].Should().Be(0x89, "the caller owns its response buffer");
        allocated.Should().BeLessThan(second.Length + 256, "a blank map of the same size needs no compressor");
    }

    // The shared array pool adds its own objects to a call that finds it cold, which a busy host can cause at any time.
    // It can only add, and an encoder that copies its output does so on every call.
    private static (byte[] Png, long Allocated) EncodeWithLeastAllocation(SKPixmap pixels)
        => Enumerable.Range(0, 10).Select(_ =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var png = SparsePngEncoder.TryEncode(pixels)!;
            return (png, GC.GetAllocatedBytesForCurrentThread() - before);
        }).MinBy(static encode => encode.Item2);

    [UnitTest]
    public void TryEncode_ScatteredEdgePixels_PreservesEmptyRowsAndPartialAlpha()
    {
        foreach (var width in new[] { 64, 257, 512 })
        {
            var info = new SKImageInfo(width, 511, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            surface.Canvas.Clear(SKColors.Transparent);
            using var pixels = surface.PeekPixels();
            var rgba = pixels.GetPixelSpan<uint>();
            for (var y = 0; y < info.Height; y += 3)
            {
                if (y is < 90 or > 420)
                {
                    rgba[y * width] = 0x80402010;
                    rgba[(y + 1) * width - 1] = 0xff234567;
                }
            }

            SparsePngEncoder.TryEncode(pixels).Should().NotBeNull();
            AssertSparsePng(surface, info);
        }
    }

    [UnitTest]
    public void TryEncode_BlankMapsOfDifferentSizes_RechecksTheWholeSurface()
    {
        AssertBlankThenLastPixel(257, 253);
        AssertBlankThenLastPixel(253, 257);
        AssertBlankThenLastPixel(257, 253);
    }

    private static void AssertBlankThenLastPixel(int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        AssertSparsePng(surface, info);
        using var paint = new SKPaint();
        paint.Color = SKColors.Red;
        surface.Canvas.DrawRect(width - 1, height - 1, 1, 1, paint);
        AssertSparsePng(surface, info);
    }

    [UnitTest]
    public void EncodeInteractiveSurface_SparseAntialiasedPoints_PreservesStraightRgba()
    {
        var info = new SKImageInfo(257, 253, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(45, 105, 165) };
        surface.Canvas.DrawCircle(0.5f, 0, 3.2f, paint);
        surface.Canvas.DrawCircle(256.5f, 252, 4.5f, paint);
        paint.Color = new SKColor(237, 16, 0, 141);
        surface.Canvas.DrawCircle(253.25f, 249.75f, 4, paint);

        AssertSparsePng(surface, info);
        surface.Canvas.Clear(SKColors.Transparent);
        AssertSparsePng(surface, info);
    }

    [UnitTest]
    public void EncodeInteractiveSurface_EveryPremultipliedChannelAndAlpha_MatchesSkia()
    {
        var info = new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        for (var start = 0; start < 256; start += 2)
        {
            surface.Canvas.Clear(SKColors.Transparent);
            using var pixels = surface.PeekPixels();
            var bytes = pixels.GetPixelSpan();
            for (var alpha = start; alpha < start + 2; alpha++)
            {
                for (var channel = 0; channel <= alpha; channel++)
                {
                    var offset = ((alpha - start) * 256 + channel) * 128 * 4;
                    bytes[offset] = (byte)channel;
                    bytes[offset + 1] = (byte)(alpha - channel);
                    bytes[offset + 2] = (byte)(channel / 2);
                    bytes[offset + 3] = (byte)alpha;
                }
            }

            AssertSparsePng(surface, info);
        }
    }

    [UnitTest]
    public void EncodeInteractiveSurface_RepeatingSinglePixels_AvoidsGrowingThePng()
    {
        var info = new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        using var pixels = surface.PeekPixels();
        var rgba = pixels.GetPixelSpan<uint>();
        for (var i = 0; i < rgba.Length; i += 64)
        {
            rgba[i] = 0xff1279c7;
        }

        var png = SkiaMapRenderer.EncodeInteractiveSurface(surface, "png");
        png.Length.Should().BeLessThanOrEqualTo(EncodeUsingSkia(surface).Length);
    }

    [UnitTest]
    public void EncodeInteractiveSurface_DenseOrNonRgbaPixels_KeepsSkiaEncoding()
    {
        foreach (var colorType in new[] { SKColorType.Rgba8888, SKColorType.Bgra8888 })
        {
            using var surface = SKSurface.Create(new SKImageInfo(256, 256, colorType, SKAlphaType.Premul));
            surface.Canvas.Clear(colorType == SKColorType.Rgba8888 ? SKColors.SteelBlue : SKColors.Transparent);

            SkiaMapRenderer.EncodeInteractiveSurface(surface, "png").Should().Equal(EncodeUsingSkia(surface));
        }
    }

    [UnitTheory]
    [InlineData(256, 256)]
    [InlineData(257, 255)]
    public void TryEncode_UnfilteredPointMaps_PreservesAllStraightChannelsAcrossRows(int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        using var pixels = surface.PeekPixels();
        var rgba = pixels.GetPixelSpan<uint>();
        var index = rgba.Length;
        for (var alpha = 0; alpha <= 255; alpha++)
        {
            for (var channel = 0; channel <= alpha; channel++)
            {
                rgba[--index] = (uint)(alpha << 24 | channel << 16 | (alpha - channel) << 8 | channel / 2);
            }
        }

        SparsePngEncoder.TryEncode(pixels).Should().BeNull();
        SparsePngEncoder.TryEncode(pixels, SKPngEncoderFilterFlags.Sub).Should().BeNull();
        var png = SparsePngEncoder.TryEncode(pixels, SKPngEncoderFilterFlags.None);
        png.Should().NotBeNull();
        var response = SkiaMapRenderer.EncodeInteractiveSurface(surface, "png", SKPngEncoderFilterFlags.None);
        response.Should().Equal(png!);
        var straight = info.WithAlphaType(SKAlphaType.Unpremul);
        using var expected = SKBitmap.Decode(EncodeUsingSkia(surface), straight);
        using var actual = SKBitmap.Decode(response, straight);
        actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()).Should().BeTrue();
    }

    [UnitTest]
    public void TryEncode_UnfilteredMixedRows_PreservesEveryTailWidth()
    {
        ReadOnlySpan<uint> colors = [0, 0xff395163, 0x80402010, 0x01010001, 0xfefe80fe];
        for (var width = 64; width < 72; width++)
        {
            var info = new SKImageInfo(width, 64, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            using var pixels = surface.PeekPixels();
            var rgba = pixels.GetPixelSpan<uint>();
            rgba[..width].Clear();
            rgba.Slice(width, width).Fill(colors[1]);
            rgba.Slice(width * 2, width).Fill(colors[2]);
            for (var i = width * 3; i < rgba.Length; i++)
            {
                rgba[i] = colors[i % colors.Length];
            }

            var png = SparsePngEncoder.TryEncode(pixels, SKPngEncoderFilterFlags.None);
            png.Should().NotBeNull();
            var straight = info.WithAlphaType(SKAlphaType.Unpremul);
            using var expected = SKBitmap.Decode(EncodeUsingSkia(surface), straight);
            using var actual = SKBitmap.Decode(png!, straight);
            actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()).Should().BeTrue("width {0}", width);
        }
    }

    [UnitTest]
    public void TryEncode_UnfilteredPointMapAbovePixelBudget_LeavesEncodingToSkia()
    {
        var info = new SKImageInfo(257, 256, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.SteelBlue);
        using var pixels = surface.PeekPixels();
        SparsePngEncoder.TryEncode(pixels, SKPngEncoderFilterFlags.None).Should().BeNull();
    }

    private static void AssertSparsePng(SKSurface surface, SKImageInfo info)
    {
        var png = SkiaMapRenderer.EncodeInteractiveSurface(surface, "png");
        var points = SkiaMapRenderer.EncodeInteractiveSurface(surface, "png", SKPngEncoderFilterFlags.None);
        points.Should().Equal(png, "sparse encoding takes precedence over the fallback filter");
        png[25].Should().Be(6, "sparse maps should still use RGBA");
        var idat = png.AsSpan().IndexOf("IDAT"u8);
        idat.Should().BePositive();
        var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(idat - 4));
        using var chunk = new MemoryStream(png, idat + 4, length);
        using var stream = new ZLibStream(chunk, CompressionMode.Decompress);
        stream.ReadByte().Should().Be(0, "sparse rows are encoded without a predictor");

        var straight = info.WithAlphaType(SKAlphaType.Unpremul);
        var reference = EncodeUsingSkia(surface);
        png.AsSpan(0, idat - 4).SequenceEqual(reference.AsSpan(0, idat - 4)).Should().BeTrue();
        using var expected = SKBitmap.Decode(reference, straight);
        using var actual = SKBitmap.Decode(png, straight);
        actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()).Should().BeTrue();
    }

    private static byte[] EncodeUsingSkia(SKSurface surface)
    {
        using var pixels = surface.PeekPixels();
        using var png = pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, zLibLevel: 1));
        return png!.ToArray();
    }
}
