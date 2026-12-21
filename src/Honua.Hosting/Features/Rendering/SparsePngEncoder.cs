// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using Honua.Infrastructure.Helpers;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static class SparsePngEncoder
{
    private static readonly Lazy<byte[]?> StraightChannels = new(BuildChannelTable);
    private sealed record TransparentPng(SKSizeI Size, byte[] Bytes);
    private static TransparentPng? _lastTransparent;

    internal static byte[]? TryEncode(SKPixmap pixels)
    {
        var info = pixels.Info;
        if (!BitConverter.IsLittleEndian || info.ColorType != SKColorType.Rgba8888 ||
            info.AlphaType != SKAlphaType.Premul || info.ColorSpace is not null ||
            info.Width is < 64 or > 512 || info.Height is < 64 or > 512 || pixels.RowBytes != info.RowBytes)
        {
            return null;
        }

        ReadOnlySpan<uint> rgba = pixels.GetPixelSpan<uint>();
        // At higher densities a repeating dot pattern can compress better with Skia's predictor.
        Span<int> offsets = stackalloc int[Math.Min(1024, rgba.Length / 128)];
        var count = FindSparsePixels(rgba, offsets);
        if (count < 0)
        {
            return null;
        }

        return EncodeSparse(info, rgba, offsets[..count]);
    }

    private static byte[]? EncodeSparse(SKImageInfo info, ReadOnlySpan<uint> rgba, ReadOnlySpan<int> offsets)
    {
        // Only an entirely zeroed pixmap can reuse this single template. Never
        // retain feature pixels or expose shared storage to a response writer.
        var size = new SKSizeI(info.Width, info.Height);
        if (offsets.IsEmpty && Volatile.Read(ref _lastTransparent) is { } blank && blank.Size == size)
        {
            return (byte[])blank.Bytes.Clone();
        }

        // Unfiltered rows keep both the zero filter byte and transparent pixels in the same run.
        var length = (info.RowBytes + 1) * info.Height;
        using var buffer = new PooledByteBuffer(length);
        var rows = buffer.GetSpan(length)[..length];
        rows.Clear();
        if (offsets.IsEmpty)
        {
            var bytes = Encode(rows, size);
            Volatile.Write(ref _lastTransparent, new TransparentPng(size, (byte[])bytes.Clone()));
            return bytes;
        }

        if (StraightChannels.Value is not { } channels)
        {
            return null;
        }

        foreach (var index in offsets)
        {
            var offset = index * 4 + index / info.Width + 1;
            WriteStraightRgba(rows.Slice(offset, 4), rgba[index], channels);
        }

        return Encode(rows, size);
    }

    private static int FindSparsePixels(ReadOnlySpan<uint> pixels, Span<int> offsets)
    {
        var count = 0;
        var index = 0;
        while (index < pixels.Length)
        {
            var skip = pixels[index..].IndexOfAnyExcept(0u);
            if (skip < 0)
            {
                break;
            }

            index += skip;
            // Decline solid fills as soon as we see more than 16 consecutive colored pixels.
            if (count == offsets.Length || (count >= 16 && offsets[count - 16] == index - 16))
            {
                return -1;
            }

            offsets[count++] = index++;
        }

        return count;
    }

    private static void WriteStraightRgba(Span<byte> target, uint pixel, byte[] channels)
    {
        var alpha = (int)(pixel >> 24);
        var start = alpha * 256;
        target[0] = channels[start + (byte)pixel];
        target[1] = channels[start + (byte)(pixel >> 8)];
        target[2] = channels[start + (byte)(pixel >> 16)];
        target[3] = (byte)alpha;
    }

    // Skia's PNG encoder rounds differently from ReadPixels when removing premultiplication.
    // Sample all valid channel/alpha pairs once using the installed encoder to preserve that rounding.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code",
        Justification = "SkiaSharp native factories can return null on allocation failure despite managed annotations.")]
    private static byte[]? BuildChannelTable()
    {
        var info = new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        using var pixels = surface?.PeekPixels();
        if (pixels is null)
        {
            return null;
        }

        var rgba = pixels.GetPixelSpan<uint>();
        rgba.Clear();
        for (var alpha = 0; alpha < 256; alpha++)
        {
            for (var channel = 0; channel <= alpha; channel++)
            {
                rgba[alpha * 256 + channel] = ((uint)alpha << 24) | ((uint)channel * 0x010101u);
            }
        }

        using var png = pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, zLibLevel: 1));
        using var bitmap = png is null ? null : SKBitmap.Decode(png.ToArray(), info.WithAlphaType(SKAlphaType.Unpremul));
        if (bitmap is null)
        {
            return null;
        }

        var bytes = bitmap.GetPixelSpan();
        var table = new byte[256 * 256];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = bytes[i * 4];
        }

        return table;
    }

    private static byte[] Encode(ReadOnlySpan<byte> rows, SKSizeI size)
    {
        using var compressed = new PooledByteBuffer(4096);
        var options = new ZLibCompressionOptions
        {
            CompressionLevel = 1,
            CompressionStrategy = ZLibCompressionStrategy.RunLengthEncoding
        };
        using (var zlib = new ZLibStream(compressed, options, leaveOpen: true))
        {
            zlib.Write(rows);
        }

        // Signature, IHDR, sBIT, IDAT framing and IEND total 73 bytes.
        using var output = new MemoryStream(compressed.WrittenSpan.Length + 73);
        PngChunks.WriteHeader(output, size, PngChunks.Rgba);
        PngChunks.WriteChunk(output, "sBIT"u8, [8, 8, 8, 8]);
        PngChunks.WriteChunk(output, "IDAT"u8, compressed.WrittenSpan);
        PngChunks.WriteChunk(output, "IEND"u8, []);
        // The stream owns its buffer. Exclude spare capacity if the chunk layout changes.
        return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
    }
}
