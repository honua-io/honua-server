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
        const uint entrySignature = 0x02014b50;
        const uint endOfDirectorySignature = 0x06054b50;
        var directoryLength = entries * EntryLength;
        var zip = new byte[directoryLength + EndOfDirectoryLength];
        for (var entry = 0; entry < entries; entry++)
        {
            var record = zip.AsSpan(entry * EntryLength, EntryLength);
            BinaryPrimitives.WriteUInt32LittleEndian(record, entrySignature);
            BinaryPrimitives.WriteUInt16LittleEndian(record[28..], 1);
            record[^1] = (byte)'a';
        }

        var end = zip.AsSpan(directoryLength);
        BinaryPrimitives.WriteUInt32LittleEndian(end, endOfDirectorySignature);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], (ushort)entries);
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], (ushort)entries);
        BinaryPrimitives.WriteInt32LittleEndian(end[12..], directoryLength);
        return new MemoryStream(zip);
    }
}
