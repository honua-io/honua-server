// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;

namespace Honua.Core.Features.Raster.CogParser;

public sealed record PostgisRasterWkbTile
{
    public required int ActualWidth { get; init; }

    public required int ActualHeight { get; init; }

    public required int StoredTileWidth { get; init; }

    public required int BandCount { get; init; }

    public required string PixelType { get; init; }

    public required int BitsPerSample { get; init; }

    public required double UpperLeftX { get; init; }

    public required double UpperLeftY { get; init; }

    public required double ScaleX { get; init; }

    public required double ScaleY { get; init; }

    public double SkewX { get; init; }

    public double SkewY { get; init; }

    public required int Srid { get; init; }

    public double?[] BandNoData { get; init; } = [];

    public bool SourceIsLittleEndian { get; init; } = true;

    public byte[]? ChunkyPixels { get; init; }

    public IReadOnlyList<byte[]>? PlanarBands { get; init; }
}

public static class PostgisRasterWkbEncoder
{
    private const int HeaderSizeBytes = 61;
    private const byte LittleEndianFlag = 1;
    private const byte HasNoDataBit = 0x40;

    private readonly record struct PixelFormatSpec(byte WkbPixType, string PostgisName, int SampleBytes);

    private sealed class BandWriteState
    {
        public required byte[] Destination { get; init; }

        public required int Offset { get; init; }

        public required PostgisRasterWkbTile Tile { get; init; }

        public required PixelFormatSpec Format { get; init; }

        public required int Band { get; init; }

        public double? NoData { get; init; }
    }

    public static string ToPostgisPixelType(string cogPixelType, int bitsPerSample)
        => ResolveFormat(cogPixelType, bitsPerSample).PostgisName;

    public static byte[] Encode(PostgisRasterWkbTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        ValidateDimensions(tile);

        var format = ResolveFormat(tile.PixelType, tile.BitsPerSample);
        var bandPixelBytes = checked(tile.ActualWidth * tile.ActualHeight * format.SampleBytes);
        var perBandBytes = checked(1 + format.SampleBytes + bandPixelBytes);
        var totalBytes = checked(HeaderSizeBytes + (tile.BandCount * perBandBytes));
        var buffer = new byte[totalBytes];

        WriteHeader(buffer.AsSpan(0, HeaderSizeBytes), tile);
        var offset = HeaderSizeBytes;
        for (var band = 0; band < tile.BandCount; band++)
        {
            offset = WriteBand(new BandWriteState
            {
                Destination = buffer,
                Offset = offset,
                Tile = tile,
                Format = format,
                Band = band,
                NoData = band < tile.BandNoData.Length ? tile.BandNoData[band] : null,
            });
        }

        return buffer;
    }

    private static void ValidateDimensions(PostgisRasterWkbTile tile)
    {
        if (tile.ActualWidth is <= 0 or > ushort.MaxValue || tile.ActualHeight is <= 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(tile), "PostGIS raster tile dimensions must be between 1 and 65535.");
        }

        if (tile.StoredTileWidth < tile.ActualWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(tile), "StoredTileWidth cannot be smaller than ActualWidth.");
        }

        if (tile.BandCount is <= 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(tile), "PostGIS raster band count must be between 1 and 65535.");
        }

        if (tile.ChunkyPixels is null && tile.PlanarBands is null)
        {
            throw new ArgumentException("Either ChunkyPixels or PlanarBands must be supplied.", nameof(tile));
        }

        if (tile.PlanarBands is not null && tile.PlanarBands.Count < tile.BandCount)
        {
            throw new ArgumentException("PlanarBands must provide one buffer per band.", nameof(tile));
        }
    }

    private static void WriteHeader(Span<byte> header, PostgisRasterWkbTile tile)
    {
        header[0] = LittleEndianFlag;
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(1, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(3, 2), (ushort)tile.BandCount);
        BinaryPrimitives.WriteDoubleLittleEndian(header.Slice(5, 8), tile.ScaleX);
        BinaryPrimitives.WriteDoubleLittleEndian(header.Slice(13, 8), tile.ScaleY);
        BinaryPrimitives.WriteDoubleLittleEndian(header.Slice(21, 8), tile.UpperLeftX);
        BinaryPrimitives.WriteDoubleLittleEndian(header.Slice(29, 8), tile.UpperLeftY);
        BinaryPrimitives.WriteDoubleLittleEndian(header.Slice(37, 8), tile.SkewX);
        BinaryPrimitives.WriteDoubleLittleEndian(header.Slice(45, 8), tile.SkewY);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(53, 4), tile.Srid);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(57, 2), (ushort)tile.ActualWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(59, 2), (ushort)tile.ActualHeight);
    }

    private static int WriteBand(BandWriteState state)
    {
        var offset = state.Offset;
        var hasNoData = state.NoData.HasValue && double.IsFinite(state.NoData.Value);
        state.Destination[offset++] = hasNoData ? (byte)(state.Format.WkbPixType | HasNoDataBit) : state.Format.WkbPixType;
        WriteNoData(state.Destination.AsSpan(offset, state.Format.SampleBytes), state.Format.WkbPixType, hasNoData ? state.NoData!.Value : 0d);
        offset += state.Format.SampleBytes;

        return state.Tile.PlanarBands is not null
            ? CopyPlanarBand(state, offset)
            : CopyChunkyBand(state, offset);
    }

    private static int CopyPlanarBand(BandWriteState state, int dstOffset)
    {
        var tile = state.Tile;
        var sampleBytes = state.Format.SampleBytes;
        var source = tile.PlanarBands![state.Band];
        var srcRowStride = checked(tile.StoredTileWidth * sampleBytes);
        var dstRowBytes = checked(tile.ActualWidth * sampleBytes);
        var required = checked((tile.ActualHeight - 1) * srcRowStride + dstRowBytes);
        if (source.Length < required)
        {
            throw new InvalidDataException($"Planar tile buffer for band {state.Band + 1} is truncated.");
        }

        var needsSwap = !tile.SourceIsLittleEndian && sampleBytes > 1;
        for (var row = 0; row < tile.ActualHeight; row++)
        {
            var srcRow = source.AsSpan(row * srcRowStride, dstRowBytes);
            var dstRow = state.Destination.AsSpan(dstOffset, dstRowBytes);
            if (needsSwap)
            {
                CopyReversedRow(srcRow, dstRow, sampleBytes);
            }
            else
            {
                srcRow.CopyTo(dstRow);
            }

            dstOffset += dstRowBytes;
        }

        return dstOffset;
    }

    private static int CopyChunkyBand(BandWriteState state, int dstOffset)
    {
        var tile = state.Tile;
        var sampleBytes = state.Format.SampleBytes;
        var source = tile.ChunkyPixels!;
        var pixelStride = checked(tile.BandCount * sampleBytes);
        var srcRowStride = checked(tile.StoredTileWidth * pixelStride);
        var required = checked((tile.ActualHeight - 1) * srcRowStride + (tile.ActualWidth * pixelStride));
        if (source.Length < required)
        {
            throw new InvalidDataException("Chunky tile pixel buffer is truncated.");
        }

        var needsSwap = !tile.SourceIsLittleEndian && sampleBytes > 1;
        var bandByteOffset = state.Band * sampleBytes;
        for (var row = 0; row < tile.ActualHeight; row++)
        {
            var rowBase = (row * srcRowStride) + bandByteOffset;
            for (var col = 0; col < tile.ActualWidth; col++)
            {
                var srcSample = source.AsSpan(rowBase + (col * pixelStride), sampleBytes);
                var dstSample = state.Destination.AsSpan(dstOffset, sampleBytes);
                if (needsSwap)
                {
                    CopyReversedSample(srcSample, dstSample);
                }
                else
                {
                    srcSample.CopyTo(dstSample);
                }

                dstOffset += sampleBytes;
            }
        }

        return dstOffset;
    }

    private static void CopyReversedRow(ReadOnlySpan<byte> src, Span<byte> dst, int sampleBytes)
    {
        for (var i = 0; i < src.Length; i += sampleBytes)
        {
            CopyReversedSample(src.Slice(i, sampleBytes), dst.Slice(i, sampleBytes));
        }
    }

    private static void CopyReversedSample(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (var i = 0; i < src.Length; i++)
        {
            dst[i] = src[src.Length - 1 - i];
        }
    }

    private static void WriteNoData(Span<byte> target, byte pixType, double value)
    {
        switch (pixType)
        {
            case 3:
                target[0] = unchecked((byte)(sbyte)Math.Clamp(Math.Round(value), sbyte.MinValue, sbyte.MaxValue));
                break;
            case 4:
                target[0] = (byte)Math.Clamp(Math.Round(value), byte.MinValue, byte.MaxValue);
                break;
            case 5:
                BinaryPrimitives.WriteInt16LittleEndian(target, (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue));
                break;
            case 6:
                BinaryPrimitives.WriteUInt16LittleEndian(target, (ushort)Math.Clamp(Math.Round(value), ushort.MinValue, ushort.MaxValue));
                break;
            case 7:
                BinaryPrimitives.WriteInt32LittleEndian(target, (int)Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue));
                break;
            case 8:
                BinaryPrimitives.WriteUInt32LittleEndian(target, (uint)Math.Clamp(Math.Round(value), uint.MinValue, uint.MaxValue));
                break;
            case 10:
                BinaryPrimitives.WriteSingleLittleEndian(target, (float)value);
                break;
            case 11:
                BinaryPrimitives.WriteDoubleLittleEndian(target, value);
                break;
            default:
                target.Clear();
                break;
        }
    }

    private static PixelFormatSpec ResolveFormat(string cogPixelType, int bitsPerSample)
        => (cogPixelType, bitsPerSample) switch
        {
            ("int8", _) => new(3, "8BSI", 1),
            ("uint8", _) or (_, 8) => new(4, "8BUI", 1),
            ("int16", _) => new(5, "16BSI", 2),
            ("uint16", _) or (_, 16) => new(6, "16BUI", 2),
            ("int32", _) => new(7, "32BSI", 4),
            ("uint32", _) => new(8, "32BUI", 4),
            ("float32", _) or (_, 32) => new(10, "32BF", 4),
            ("float64", _) or (_, 64) => new(11, "64BF", 8),
            _ => throw new NotSupportedException($"Pixel type '{cogPixelType}' ({bitsPerSample}-bit) is not supported by PostGIS raster WKB."),
        };
}
