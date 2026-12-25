// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Honua.Infrastructure.Helpers;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static class SparsePngEncoder
{
    private const int SmallMapPixels = 256 * 256;
    private const int BlockBytes = 32 * 1024;
    private static readonly Lazy<byte[]?> StraightChannels = new(BuildChannelTable);
    private sealed record TransparentPng(SKSizeI Size, byte[] Bytes);
    private static TransparentPng? _lastTransparent;

    internal static byte[]? TryEncode(SKPixmap pixels, SKPngEncoderFilterFlags? filter = null)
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
            // Only the transparent circle layer opts out of prediction. Leave other
            // filters and larger maps to Skia.
            return filter == SKPngEncoderFilterFlags.None && rgba.Length <= SmallMapPixels &&
                StraightChannels.Value is { } channels
                ? EncodePoints(new SKSizeI(info.Width, info.Height), rgba, channels)
                : null;
        }

        return EncodeSparse(info, rgba, offsets[..count]);
    }

    private static byte[] EncodePoints(SKSizeI size, ReadOnlySpan<uint> rgba, byte[] channels)
    {
        // Repeated circle edges benefit from matching beyond runs of transparent pixels.
        using var compressed = new PooledByteBuffer(BlockBytes);
        using (var zlib = new ZLibStream(compressed, new ZLibCompressionOptions { CompressionLevel = 2 }, leaveOpen: true))
        {
            var stride = size.Width * 4 + 1;
            var rowsPerBlock = BlockBytes / stride;
            using var buffer = new PooledByteBuffer(rowsPerBlock * stride);
            var block = buffer.GetSpan(rowsPerBlock * stride);
            for (var y = 0; y < size.Height; y += rowsPerBlock)
            {
                var count = Math.Min(rowsPerBlock, size.Height - y);
                for (var row = 0; row < count; row++)
                {
                    var source = rgba.Slice((y + row) * size.Width, size.Width);
                    WritePointRow(block.Slice(row * stride, stride), source, channels);
                }

                zlib.Write(block[..(count * stride)]);
            }
        }

        return WritePng(compressed.WrittenSpan, size);
    }

    private static void WritePointRow(Span<byte> row, ReadOnlySpan<uint> source, byte[] channels)
    {
        row[0] = 0;
        var x = 0;
        // Clear backgrounds and opaque interiors already have the right RGBA bytes.
        // Avoid copying first if all eight sampled pixels need conversion.
        if (Vector256.IsHardwareAccelerated && ConversionMask(source) != byte.MaxValue)
        {
            x = WriteVectorBlocks(row[1..], source, channels);
        }

        for (; x < source.Length; x++)
        {
            var pixel = source[x];
            var target = row.Slice(x * 4 + 1, 4);
            if (pixel == 0 || pixel >= 0xff000000u)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(target, pixel);
            }
            else
            {
                WriteStraightRgba(target, pixel, channels);
            }
        }
    }

    private static int WriteVectorBlocks(Span<byte> rgba, ReadOnlySpan<uint> source, byte[] channels)
    {
        var length = source.Length - source.Length % Vector256<uint>.Count;
        MemoryMarshal.AsBytes(source[..length]).CopyTo(rgba);
        for (var x = 0; x < length; x += Vector256<uint>.Count)
        {
            var edges = ConversionMask(source[x..]);
            while (edges != 0)
            {
                var index = x + BitOperations.TrailingZeroCount(edges);
                WriteStraightRgba(rgba.Slice(index * 4, 4), source[index], channels);
                edges &= edges - 1;
            }
        }

        return length;
    }

    private static uint ConversionMask(ReadOnlySpan<uint> source)
    {
        var pixels = Vector256.Create(source);
        var straight = Vector256.Equals(pixels, Vector256<uint>.Zero) |
            Vector256.GreaterThanOrEqual(pixels, Vector256.Create(0xff000000u));
        return (~straight).ExtractMostSignificantBits();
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

        var channels = offsets.IsEmpty ? Array.Empty<byte>() : StraightChannels.Value;
        if (channels is null)
        {
            return null;
        }

        var bytes = Encode(new SparseRows(rgba, offsets, channels), size);
        if (offsets.IsEmpty)
        {
            Volatile.Write(ref _lastTransparent, new TransparentPng(size, (byte[])bytes.Clone()));
        }

        return bytes;
    }

    private readonly ref struct SparseRows(ReadOnlySpan<uint> rgba, ReadOnlySpan<int> offsets, byte[] channels)
    {
        private readonly ReadOnlySpan<uint> _rgba = rgba;
        private readonly ReadOnlySpan<int> _offsets = offsets;

        internal void Compress(Stream output, SKSizeI size)
        {
            // Keep a single write for small images. Prepare the rows before starting zlib.
            if (_rgba.Length > SmallMapPixels)
            {
                using var encoder = CreateEncoder(output);
                WriteBlocks(encoder, size);
                return;
            }

            var length = (size.Width * 4 + 1) * size.Height;
            using var buffer = new PooledByteBuffer(length);
            var rows = buffer.GetSpan(length)[..length];
            rows.Clear();
            foreach (var index in _offsets)
            {
                var offset = index * 4 + index / size.Width + 1;
                WriteStraightRgba(rows.Slice(offset, 4), _rgba[index], channels);
            }

            using var zlib = CreateEncoder(output);
            zlib.Write(rows);
        }

        private void WriteBlocks(Stream stream, SKSizeI size)
        {
            // Include each row's zero filter byte in the block budget. Otherwise a
            // 512 x 512 image just exceeds 1 MiB and rents a 2 MiB array from the pool.
            var stride = size.Width * 4 + 1;
            var rowsPerBlock = BlockBytes / stride;
            var capacity = rowsPerBlock * stride;
            using var buffer = new PooledByteBuffer(capacity);
            var block = buffer.GetSpan(capacity);
            var next = 0;
            var needsClear = true;
            for (var y = 0; y < size.Height; y += rowsPerBlock)
            {
                var count = Math.Min(rowsPerBlock, size.Height - y);
                var rows = block[..(count * stride)];
                if (needsClear)
                {
                    rows.Clear();
                    needsClear = false;
                }

                var end = (y + count) * size.Width;
                while (next < _offsets.Length && _offsets[next] < end)
                {
                    var index = _offsets[next++];
                    var local = index - y * size.Width;
                    var offset = local * 4 + local / size.Width + 1;
                    WriteStraightRgba(rows.Slice(offset, 4), _rgba[index], channels);
                    needsClear = true;
                }

                stream.Write(rows);
            }
        }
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

    private static ZLibStream CreateEncoder(Stream output)
    {
        var options = new ZLibCompressionOptions
        {
            CompressionLevel = 1,
            CompressionStrategy = ZLibCompressionStrategy.RunLengthEncoding
        };
        return new ZLibStream(output, options, leaveOpen: true);
    }

    private static byte[] Encode(SparseRows rows, SKSizeI size)
    {
        using var compressed = new PooledByteBuffer(4096);
        rows.Compress(compressed, size);
        return WritePng(compressed.WrittenSpan, size);
    }

    private static byte[] WritePng(ReadOnlySpan<byte> compressed, SKSizeI size)
    {
        // Signature, IHDR, sBIT, IDAT framing and IEND total 73 bytes.
        using var output = new MemoryStream(compressed.Length + 73);
        PngChunks.WriteHeader(output, size, PngChunks.Rgba);
        PngChunks.WriteChunk(output, "sBIT"u8, [8, 8, 8, 8]);
        PngChunks.WriteChunk(output, "IDAT"u8, compressed);
        PngChunks.WriteChunk(output, "IEND"u8, []);
        // The stream owns its buffer. Exclude spare capacity if the chunk layout changes.
        return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
    }
}
