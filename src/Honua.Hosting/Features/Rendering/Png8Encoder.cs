// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.IO.Compression;
using Honua.Infrastructure.Helpers;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static class Png8Encoder
{
    private const int MaxPaletteEntries = 256;
    private const int MaxPooledBytes = 512 * 1024;

    // Keep less than 4 MiB of idle compression buffers across all workers, even after large maps.
    private static readonly ArrayPool<byte> CompressionPool = ArrayPool<byte>.Create(
        maxArrayLength: MaxPooledBytes, maxArraysPerBucket: 4);

    internal static byte[] Encode(SKSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);

        var (size, palette, indices) = ReadPaletteAndIndices(surface);

        // Reserve only the header and palette until the compressed size is known.
        using var output = new MemoryStream(128);
        PngChunks.WriteHeader(output, size, PngChunks.Indexed);
        WritePaletteChunks(output, palette);
        WriteIdatChunk(output, indices, size.Width);
        PngChunks.WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
    }

    private static (SKSizeI Size, uint[] Palette, byte[] Indices) ReadPaletteAndIndices(SKSurface surface)
    {
        using var snapshot = surface.Snapshot();
        var width = snapshot.Width;
        var height = snapshot.Height;
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(surface), "Render surface dimensions must be positive.");
        }

        var byteCount = checked(width * height * 4);
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        if (!snapshot.ReadPixels(info, bitmap.GetPixels(), info.RowBytes, 0, 0))
        {
            throw new InvalidOperationException("Failed to read pixels from render surface for PNG8 encoding.");
        }

        var (palette, indices) = BuildPaletteAndIndices(bitmap.GetPixelSpan()[..byteCount]);
        return (new SKSizeI(width, height), palette, indices);
    }

    private static void WritePaletteChunks(Stream output, uint[] palette)
    {
        var plte = new byte[palette.Length * 3];
        var lastNonOpaqueIndex = -1;
        for (var i = 0; i < palette.Length; i++)
        {
            var color = palette[i];
            plte[i * 3] = (byte)(color & 0xFF);
            plte[i * 3 + 1] = (byte)((color >> 8) & 0xFF);
            plte[i * 3 + 2] = (byte)((color >> 16) & 0xFF);
            if (((color >> 24) & 0xFF) < 255)
            {
                lastNonOpaqueIndex = i;
            }
        }

        PngChunks.WriteChunk(output, "PLTE"u8, plte);
        if (lastNonOpaqueIndex < 0)
        {
            return;
        }

        var trns = new byte[lastNonOpaqueIndex + 1];
        for (var i = 0; i <= lastNonOpaqueIndex; i++)
        {
            trns[i] = (byte)((palette[i] >> 24) & 0xFF);
        }

        PngChunks.WriteChunk(output, "tRNS"u8, trns);
    }

    private static void WriteIdatChunk(MemoryStream output, byte[] indices, int width)
    {
        var height = indices.Length / width;
        // Fastest zlib can expand noisy data by over 5%. Leave 10% headroom on large maps
        // without reserving an entire frame for compressible content.
        var scanlineBytes = indices.Length + height;
        var capacityHint = scanlineBytes > MaxPooledBytes ? scanlineBytes + scanlineBytes / 10 : 0;
        using var idatBuffer = new PooledByteBuffer(CompressionPool, capacityHint: capacityHint);
        using (var zlib = new ZLibStream(idatBuffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[width + 1];
            row[0] = 0;
            for (var y = 0; y < height; y++)
            {
                Buffer.BlockCopy(indices, y * width, row, 1, width);
                zlib.Write(row, 0, row.Length);
            }
        }

        var compressed = idatBuffer.WrittenSpan;
        // IDAT and IEND each need 12 bytes for length, type and CRC.
        output.Capacity = checked((int)output.Length + compressed.Length + 24);
        PngChunks.WriteChunk(output, "IDAT"u8, compressed);
    }

    private static (uint[] Palette, byte[] Indices) BuildPaletteAndIndices(ReadOnlySpan<byte> rgba)
    {
        var pixelCount = rgba.Length / 4;
        var indices = new byte[pixelCount];
        var exactLookup = new Dictionary<uint, byte>(MaxPaletteEntries);
        var exactPalette = new List<uint>(MaxPaletteEntries);
        var overflow = false;

        for (var i = 0; i < pixelCount; i++)
        {
            var offset = i * 4;
            var r = rgba[offset];
            var g = rgba[offset + 1];
            var b = rgba[offset + 2];
            var a = rgba[offset + 3];
            // Canonicalize fully transparent pixels so RGB noise does not waste palette slots.
            var packed = a == 0
                ? 0u
                : (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);

            if (!exactLookup.TryGetValue(packed, out var index))
            {
                if (exactPalette.Count >= MaxPaletteEntries)
                {
                    overflow = true;
                    break;
                }

                index = (byte)exactPalette.Count;
                exactLookup[packed] = index;
                exactPalette.Add(packed);
            }

            indices[i] = index;
        }

        return !overflow
            ? (exactPalette.ToArray(), indices)
            : Png8PopularityQuantizer.Quantize(rgba, indices);
    }
}
