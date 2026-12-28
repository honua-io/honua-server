// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalTiffStreamHeaderReader
{
    private const int MaxExtraBitsPerSampleBytes = 64 * 1024;
    private const int TagBitsPerSample = 258;
    private const int TypeShort = 3;
    private const int MaxBitsPerSampleCount = 512;

    private readonly record struct TiffStreamLayout
    {
        public required TiffByteOrder Order { get; init; }

        public required int HeaderSize { get; init; }

        public required int CountWidth { get; init; }

        public required int EntrySize { get; init; }

        public required int InlineWidth { get; init; }

        public required ulong IfdOffset { get; init; }
    }

    private sealed class TiffPackContext
    {
        public required byte[] Header { get; init; }

        public required byte[] CountBytes { get; init; }

        public required byte[] IfdBytes { get; init; }

        public required TiffStreamLayout Layout { get; init; }

        public required FileStream Stream { get; init; }

        public List<byte> Extra { get; } = [];
    }

    public static GdalRasterDimensionGuard.RasterDimensions? ReadLargeTiffDimensions(FileStream stream)
    {
        var header = ReadPrefix(stream, 16);
        var layout = ParseTiffStreamLayout(header, stream.Length);
        if (layout is null)
        {
            return null;
        }

        var countBytes = ReadAt(stream, (long)layout.Value.IfdOffset, layout.Value.CountWidth);
        var entryCount = countBytes is null ? null : ReadEntryCount(countBytes, layout.Value);
        if (countBytes is null || entryCount is null)
        {
            return null;
        }

        var ifdBytes = ReadAt(stream, (long)layout.Value.IfdOffset + layout.Value.CountWidth, entryCount.Value * layout.Value.EntrySize);
        if (ifdBytes is null)
        {
            return null;
        }

        var context = new TiffPackContext
        {
            Header = header,
            CountBytes = countBytes,
            IfdBytes = ifdBytes,
            Layout = layout.Value,
            Stream = stream,
        };
        var packed = PackSyntheticTiff(context);
        return packed is null ? null : GdalTiffDimensionReader.Read(packed);
    }

    public static byte[] ReadPrefix(FileStream stream, int length)
    {
        stream.Seek(0, SeekOrigin.Begin);
        var buffer = new byte[length];
        var read = ReadAtMost(stream, buffer);
        return read == length ? buffer : buffer[..read];
    }

    public static int ReadAtMost(FileStream stream, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = stream.Read(destination[total..]);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static TiffStreamLayout? ParseTiffStreamLayout(byte[] header, long streamLength)
    {
        if (!GdalTiffDimensionReader.IsTiffMagic(header) || header.Length < 8)
        {
            return null;
        }

        var order = header[0] == 0x49 ? TiffByteOrder.LittleEndian : TiffByteOrder.BigEndian;
        var version = ReadU16(header, 2, order);
        if (version == 42)
        {
            var ifdOffset = (ulong)ReadU32(header, 4, order);
            return ifdOffset >= 8 && ifdOffset + 2 <= (ulong)streamLength
                ? new TiffStreamLayout { Order = order, HeaderSize = 8, CountWidth = 2, EntrySize = 12, InlineWidth = 4, IfdOffset = ifdOffset }
                : null;
        }

        if (version == 43 && header.Length >= 16
            && ReadU16(header, 4, order) == 8 && ReadU16(header, 6, order) == 0)
        {
            var ifdOffset = ReadU64(header, 8, order);
            return ifdOffset >= 16 && ifdOffset + 8 <= (ulong)streamLength
                ? new TiffStreamLayout { Order = order, HeaderSize = 16, CountWidth = 8, EntrySize = 20, InlineWidth = 8, IfdOffset = ifdOffset }
                : null;
        }

        return null;
    }

    private static int? ReadEntryCount(byte[] countBytes, TiffStreamLayout layout)
    {
        var raw = layout.CountWidth == 8
            ? ReadU64(countBytes, 0, layout.Order)
            : ReadU16(countBytes, 0, layout.Order);
        return raw is > 0 and <= GdalTiffDimensionReader.MaxIfdEntries ? (int)raw : null;
    }

    private static byte[]? PackSyntheticTiff(TiffPackContext context)
    {
        var layout = context.Layout;
        var baseLength = layout.HeaderSize + context.CountBytes.Length + context.IfdBytes.Length;
        var entryCount = context.IfdBytes.Length / layout.EntrySize;
        for (var i = 0; i < entryCount; i++)
        {
            if (!TryRelocateOutOfLineBitsPerSample(context, i))
            {
                return null;
            }
        }

        var packed = new byte[baseLength + context.Extra.Count];
        Buffer.BlockCopy(context.Header, 0, packed, 0, layout.HeaderSize);
        WriteIfdOffset(packed, layout);
        Buffer.BlockCopy(context.CountBytes, 0, packed, layout.HeaderSize, context.CountBytes.Length);
        Buffer.BlockCopy(context.IfdBytes, 0, packed, layout.HeaderSize + context.CountBytes.Length, context.IfdBytes.Length);
        context.Extra.CopyTo(packed, baseLength);
        return packed;
    }

    private static bool TryRelocateOutOfLineBitsPerSample(TiffPackContext context, int index)
    {
        var layout = context.Layout;
        var pos = index * layout.EntrySize;
        if (ReadU16(context.IfdBytes, pos, layout.Order) != TagBitsPerSample
            || ReadU16(context.IfdBytes, pos + 2, layout.Order) != TypeShort)
        {
            return true;
        }

        var count = layout.InlineWidth == 8
            ? ReadU64(context.IfdBytes, pos + 4, layout.Order)
            : ReadU32(context.IfdBytes, pos + 4, layout.Order);
        if (count == 0 || count > MaxBitsPerSampleCount)
        {
            return false;
        }

        var byteLen = (int)(count * 2);
        if (byteLen <= layout.InlineWidth)
        {
            return true;
        }

        return TryAppendRelocatedPayload(context, pos + (layout.InlineWidth == 8 ? 12 : 8), byteLen);
    }

    private static bool TryAppendRelocatedPayload(TiffPackContext context, int valueFieldOffset, int byteLen)
    {
        if (context.Extra.Count + byteLen > MaxExtraBitsPerSampleBytes)
        {
            return false;
        }

        var layout = context.Layout;
        var fileOffset = layout.InlineWidth == 8
            ? ReadU64(context.IfdBytes, valueFieldOffset, layout.Order)
            : ReadU32(context.IfdBytes, valueFieldOffset, layout.Order);
        if (fileOffset > (ulong)long.MaxValue)
        {
            return false;
        }

        var payload = ReadAt(context.Stream, (long)fileOffset, byteLen);
        if (payload is null)
        {
            return false;
        }

        var baseLength = layout.HeaderSize + context.CountBytes.Length + context.IfdBytes.Length;
        WriteOffsetValue(context, valueFieldOffset, baseLength + context.Extra.Count);
        context.Extra.AddRange(payload);
        return true;
    }

    private static void WriteIfdOffset(byte[] packed, TiffStreamLayout layout)
    {
        if (layout.InlineWidth == 8)
        {
            WriteU64(packed.AsSpan(8, 8), (ulong)layout.HeaderSize, layout.Order);
        }
        else
        {
            WriteU32(packed.AsSpan(4, 4), (uint)layout.HeaderSize, layout.Order);
        }
    }

    private static void WriteOffsetValue(TiffPackContext context, int offset, int targetOffset)
    {
        if (context.Layout.InlineWidth == 8)
        {
            WriteU64(context.IfdBytes.AsSpan(offset, 8), (ulong)targetOffset, context.Layout.Order);
        }
        else
        {
            WriteU32(context.IfdBytes.AsSpan(offset, 4), (uint)targetOffset, context.Layout.Order);
        }
    }

    private static byte[]? ReadAt(FileStream stream, long offset, int length)
    {
        if (offset < 0 || length < 0 || offset > stream.Length - length)
        {
            return null;
        }

        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[length];
        return ReadAtMost(stream, buffer) == length ? buffer : null;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> data, int offset, TiffByteOrder order)
        => order == TiffByteOrder.LittleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));

    private static uint ReadU32(ReadOnlySpan<byte> data, int offset, TiffByteOrder order)
        => order == TiffByteOrder.LittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));

    private static ulong ReadU64(ReadOnlySpan<byte> data, int offset, TiffByteOrder order)
        => order == TiffByteOrder.LittleEndian
            ? BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8))
            : BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset, 8));

    private static void WriteU32(Span<byte> target, uint value, TiffByteOrder order)
    {
        if (order == TiffByteOrder.LittleEndian)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(target, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(target, value);
        }
    }

    private static void WriteU64(Span<byte> target, ulong value, TiffByteOrder order)
    {
        if (order == TiffByteOrder.LittleEndian)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(target, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt64BigEndian(target, value);
        }
    }
}
