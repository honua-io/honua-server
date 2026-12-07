// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;

namespace Honua.Db.Postgres.Features.Raster;

internal readonly record struct NativeTiffGrid
{
    public required double West { get; init; }

    public required double North { get; init; }

    public required double CellWidth { get; init; }

    public required double CellHeight { get; init; }
}

internal readonly record struct NativeTiffCrs
{
    public required ushort EpsgCode { get; init; }

    public required bool IsProjected { get; init; }
}

internal sealed class NativeTiffImage
{
    public required int Columns { get; init; }

    public required int Rows { get; init; }

    public required int SampleBytes { get; init; }

    public required bool Signed { get; init; }

    public required byte[] LittleEndianPixels { get; init; }

    public required NativeTiffGrid Grid { get; init; }

    public required NativeTiffCrs Crs { get; init; }

    public required string NoData { get; init; }
}

// Writes one uncompressed, single-band, little-endian integer GeoTIFF without calling GDAL.
internal static class NativeGeoTiffWriter
{
    private const int HeaderBytes = 8;
    private const int EntryBytes = 12;
    private const int InlineValueBytes = 4;
    private const int TargetStripBytes = 8192;
    private const ushort Ascii = 2;
    private const ushort Short = 3;
    private const ushort Long = 4;
    private const ushort Double = 12;
    private const ushort StripOffsetsTag = 273;

    private readonly record struct Entry(ushort Tag, ushort Type, byte[] Value)
    {
        public int Count => Value.Length / ValueBytes(Type);
    }

    internal static byte[] Write(NativeTiffImage image)
    {
        var rowBytes = checked(image.Columns * image.SampleBytes);
        var rowsPerStrip = Math.Clamp(TargetStripBytes / rowBytes, 1, image.Rows);
        var stripCount = (image.Rows + rowsPerStrip - 1) / rowsPerStrip;
        var entries = BuildEntries(image, rowsPerStrip, stripCount);
        var directoryEnd = HeaderBytes + sizeof(ushort) + entries.Count * EntryBytes + sizeof(uint);
        var pixelStart = directoryEnd + entries.Sum(static entry => ExternalBytes(entry.Value));
        var offsets = entries.Single(static entry => entry.Tag == StripOffsetsTag).Value;
        for (var strip = 0; strip < stripCount; strip++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                offsets.AsSpan(strip * sizeof(uint)), checked((uint)(pixelStart + strip * rowsPerStrip * rowBytes)));
        }

        var file = new byte[checked(pixelStart + image.LittleEndianPixels.Length)];
        WriteDirectory(file, entries, directoryEnd);
        image.LittleEndianPixels.CopyTo(file.AsSpan(pixelStart));
        return file;
    }

    private static List<Entry> BuildEntries(NativeTiffImage image, int rowsPerStrip, int stripCount)
    {
        var rowBytes = image.Columns * image.SampleBytes;
        var counts = new uint[stripCount];
        for (var strip = 0; strip < stripCount; strip++)
        {
            counts[strip] = (uint)(Math.Min(rowsPerStrip, image.Rows - strip * rowsPerStrip) * rowBytes);
        }

        const ushort uncompressed = 1, minIsBlack = 1, contiguous = 1, unsignedInteger = 1, signedInteger = 2;
        return
        [
            Longs(256, (uint)image.Columns),
            Longs(257, (uint)image.Rows),
            Shorts(258, (ushort)(image.SampleBytes * 8)),
            Shorts(259, uncompressed),
            Shorts(262, minIsBlack),
            Longs(StripOffsetsTag, new uint[stripCount]),
            Shorts(277, 1),
            Longs(278, (uint)rowsPerStrip),
            Longs(279, counts),
            Shorts(284, contiguous),
            Shorts(339, image.Signed ? signedInteger : unsignedInteger),
            Doubles(33550, image.Grid.CellWidth, image.Grid.CellHeight, 0),
            Doubles(33922, 0, 0, 0, image.Grid.West, image.Grid.North, 0),
            GeoKeys(image.Crs),
            Text(42113, image.NoData),
        ];
    }

    private static Entry GeoKeys(NativeTiffCrs crs)
    {
        const ushort modelType = 1024, rasterType = 1025, geographicType = 2048, projectedType = 3072;
        const ushort projectedModel = 1, geographicModel = 2, pixelIsArea = 1;
        return Shorts(
            34735,
            1, 1, 0, 3,
            modelType, 0, 1, crs.IsProjected ? projectedModel : geographicModel,
            rasterType, 0, 1, pixelIsArea,
            crs.IsProjected ? projectedType : geographicType, 0, 1, crs.EpsgCode);
    }

    private static void WriteDirectory(byte[] file, List<Entry> entries, int directoryEnd)
    {
        file[0] = (byte)'I';
        file[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), HeaderBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(HeaderBytes), (ushort)entries.Count);
        var position = HeaderBytes + sizeof(ushort);
        var external = directoryEnd;
        foreach (var entry in entries)
        {
            var slot = file.AsSpan(position, EntryBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(slot, entry.Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(slot[2..], entry.Type);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[4..], (uint)entry.Count);
            if (entry.Value.Length <= InlineValueBytes)
            {
                entry.Value.CopyTo(slot[8..]);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(slot[8..], (uint)external);
                entry.Value.CopyTo(file.AsSpan(external));
                external += ExternalBytes(entry.Value);
            }

            position += EntryBytes;
        }
    }

    private static int ValueBytes(ushort type) => type switch
    {
        Short => sizeof(ushort),
        Long => sizeof(uint),
        Double => sizeof(double),
        _ => sizeof(byte),
    };

    // TIFF values start on a word boundary.
    private static int ExternalBytes(byte[] value)
        => value.Length <= InlineValueBytes ? 0 : value.Length + (value.Length & 1);

    private static Entry Shorts(ushort tag, params ushort[] values)
    {
        var bytes = new byte[values.Length * sizeof(ushort)];
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index * sizeof(ushort)), values[index]);
        }

        return new Entry(tag, Short, bytes);
    }

    private static Entry Longs(ushort tag, params uint[] values)
    {
        var bytes = new byte[values.Length * sizeof(uint)];
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), values[index]);
        }

        return new Entry(tag, Long, bytes);
    }

    private static Entry Doubles(ushort tag, params double[] values)
    {
        var bytes = new byte[values.Length * sizeof(double)];
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(index * sizeof(double)), values[index]);
        }

        return new Entry(tag, Double, bytes);
    }

    private static Entry Text(ushort tag, string value)
    {
        var bytes = new byte[Encoding.ASCII.GetByteCount(value) + 1];
        Encoding.ASCII.GetBytes(value, bytes);
        return new Entry(tag, Ascii, bytes);
    }
}
