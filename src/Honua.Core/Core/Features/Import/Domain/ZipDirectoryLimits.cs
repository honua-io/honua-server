// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;

namespace Honua.Core.Features.Import.Domain;

// Walks the directory at the end of a zip file without keeping it. ZipArchive builds an object for every entry
// before any entry can be counted, so an archive is held to its limits here before it is opened.
internal static class ZipDirectoryLimits
{
    // Names, extra fields and comments included; a usual entry takes about 150 bytes.
    private const int MaxAverageEntryBytes = 1024;
    private const long MinDirectoryBytes = 1024 * 1024;

    private const uint EndOfDirectorySignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EndOfDirectorySignature = 0x06064b50;
    private const uint DirectoryEntrySignature = 0x02014b50;
    private const int EndOfDirectoryLength = 22;
    private const int Zip64LocatorLength = 20;
    private const int Zip64EndOfDirectoryLength = 56;
    private const int DirectoryEntryLength = 46;

    // An archive whose directory cannot be found passes, for ZipArchive to report as damaged.
    public static void Ensure(Stream archive, int maxEntries)
    {
        var position = archive.Position;
        try
        {
            if (FindDirectoryStart(archive) is { } start)
            {
                EnsureEntries(archive, start, maxEntries);
            }
        }
        finally
        {
            archive.Position = position;
        }
    }

    private static void EnsureEntries(Stream archive, long directoryStart, int maxEntries)
    {
        var maxDirectoryBytes = Math.Max(MinDirectoryBytes, (long)maxEntries * MaxAverageEntryBytes);
        archive.Position = directoryStart;
        var entry = new byte[DirectoryEntryLength];
        for (var entries = 1; ReadRecord(archive, entry, DirectoryEntrySignature); entries++)
        {
            if (entries > maxEntries)
            {
                throw new InvalidDataException(string.Create(
                    CultureInfo.InvariantCulture, $"The archive contains more than the maximum of {maxEntries:N0} entries."));
            }

            archive.Position += BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(28))
                + BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(30))
                + BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(32));
            if (archive.Position - directoryStart > maxDirectoryBytes)
            {
                throw new InvalidDataException(string.Create(
                    CultureInfo.InvariantCulture, $"The archive's directory of entry names is larger than the maximum of {maxDirectoryBytes:N0} bytes."));
            }
        }
    }

    private static long? FindDirectoryStart(Stream archive)
    {
        var tailLength = (int)Math.Min(archive.Length, EndOfDirectoryLength + ushort.MaxValue);
        var tail = new byte[tailLength];
        archive.Position = archive.Length - tailLength;
        archive.ReadExactly(tail);
        for (var index = tailLength - EndOfDirectoryLength; index >= 0; index--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(index)) == EndOfDirectorySignature)
            {
                return DirectoryStart(archive, archive.Length - tailLength + index, tail.AsSpan(index, EndOfDirectoryLength));
            }
        }

        return null;
    }

    private static long? DirectoryStart(Stream archive, long endOfDirectory, ReadOnlySpan<byte> record)
    {
        var start = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        var needsZip64 = start == uint.MaxValue
            || BinaryPrimitives.ReadUInt16LittleEndian(record[4..]) == ushort.MaxValue
            || BinaryPrimitives.ReadUInt16LittleEndian(record[10..]) == ushort.MaxValue;
        var directoryStart = (needsZip64 ? Zip64DirectoryStart(archive, endOfDirectory) : null) ?? start;
        return directoryStart >= 0 && directoryStart < archive.Length ? directoryStart : null;
    }

    private static long? Zip64DirectoryStart(Stream archive, long endOfDirectory)
    {
        var locator = new byte[Zip64LocatorLength];
        if (endOfDirectory < Zip64LocatorLength)
        {
            return null;
        }

        archive.Position = endOfDirectory - Zip64LocatorLength;
        if (!ReadRecord(archive, locator, Zip64LocatorSignature))
        {
            return null;
        }

        var recordStart = BinaryPrimitives.ReadInt64LittleEndian(locator.AsSpan(8));
        if (recordStart < 0 || recordStart > archive.Length - Zip64EndOfDirectoryLength)
        {
            return null;
        }

        var record = new byte[Zip64EndOfDirectoryLength];
        archive.Position = recordStart;
        return ReadRecord(archive, record, Zip64EndOfDirectorySignature)
            ? BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(48))
            : null;
    }

    private static bool ReadRecord(Stream stream, byte[] record, uint signature)
        => stream.ReadAtLeast(record, record.Length, throwOnEndOfStream: false) == record.Length
            && BinaryPrimitives.ReadUInt32LittleEndian(record) == signature;
}
