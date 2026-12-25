// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;

namespace Honua.TestKit.Infrastructure;

// Zip files that hold only a directory, so a test can declare far more entries than it could write.
public static class ZipDirectoryFiles
{
    private const int EntryLength = 47;
    private const int EndOfDirectoryLength = 22;

    // Each entry is an empty file with a one-character name.
    public static MemoryStream WithEmptyEntries(int entries)
    {
        var zip = new MemoryStream();
        WriteDirectory(zip, entries);
        WriteEndOfDirectory(zip, entries, (int)zip.Length);
        zip.Position = 0;
        return zip;
    }

    // The same directory described by the ZIP64 records, with every field of the older record at its largest value.
    public static MemoryStream WithEmptyEntriesInZip64(int entries)
    {
        const uint zip64EndSignature = 0x06064b50;
        const uint zip64LocatorSignature = 0x07064b50;
        const int zip64EndLength = 56;
        const int zip64LocatorLength = 20;
        var zip = new MemoryStream();
        WriteDirectory(zip, entries);
        var directoryLength = zip.Length;

        var end = new byte[zip64EndLength];
        BinaryPrimitives.WriteUInt32LittleEndian(end, zip64EndSignature);
        BinaryPrimitives.WriteInt64LittleEndian(end.AsSpan(4), zip64EndLength - 12);
        BinaryPrimitives.WriteInt64LittleEndian(end.AsSpan(24), entries);
        BinaryPrimitives.WriteInt64LittleEndian(end.AsSpan(32), entries);
        BinaryPrimitives.WriteInt64LittleEndian(end.AsSpan(40), directoryLength);
        zip.Write(end);

        var locator = new byte[zip64LocatorLength];
        BinaryPrimitives.WriteUInt32LittleEndian(locator, zip64LocatorSignature);
        BinaryPrimitives.WriteInt64LittleEndian(locator.AsSpan(8), directoryLength);
        BinaryPrimitives.WriteInt32LittleEndian(locator.AsSpan(16), 1);
        zip.Write(locator);

        WriteEndOfDirectory(zip, ushort.MaxValue, -1);
        zip.Position = 0;
        return zip;
    }

    private static void WriteDirectory(MemoryStream zip, int entries)
    {
        const uint entrySignature = 0x02014b50;
        var record = new byte[EntryLength];
        BinaryPrimitives.WriteUInt32LittleEndian(record, entrySignature);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(28), 1);
        record[^1] = (byte)'a';
        for (var entry = 0; entry < entries; entry++)
        {
            zip.Write(record);
        }
    }

    private static void WriteEndOfDirectory(MemoryStream zip, int entries, int directoryLength)
    {
        const uint endOfDirectorySignature = 0x06054b50;
        var end = new byte[EndOfDirectoryLength];
        BinaryPrimitives.WriteUInt32LittleEndian(end, endOfDirectorySignature);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), (ushort)entries);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), (ushort)entries);
        BinaryPrimitives.WriteInt32LittleEndian(end.AsSpan(12), directoryLength);
        BinaryPrimitives.WriteInt32LittleEndian(end.AsSpan(16), directoryLength == -1 ? -1 : 0);
        zip.Write(end);
    }
}
