// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;

namespace Honua.Db.Postgres.Features.FileImport;

// SQLite parses every table definition of a database before it runs the first statement. The definitions are
// measured here from the pages of the schema table, whose tree starts at page 1, before the file is opened.
internal static class GeoPackageSchemaSize
{
    // A GeoPackage of 1,000 layers with spatial indexes holds about 4 MB of definitions.
    internal const long MaxSchemaBytes = 16 * 1024 * 1024;

    private const int DatabaseHeaderLength = 100;
    private const byte InteriorTablePage = 0x05;
    private const byte LeafTablePage = 0x0d;
    private const int InteriorPageHeaderLength = 12;
    private const int LeafPageHeaderLength = 8;
    private const int MinPageSize = 512;
    private const int MaxPageSize = 65_536;

    // A file that is not a readable database passes, for SQLite to report as damaged.
    public static async Task EnsureWithinLimitAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(filePath);
        if (ReadPageSize(file) is not { } pageSize)
        {
            return;
        }

        var page = new byte[pageSize];
        var schemaBytes = 0L;
        var visited = new HashSet<uint>();
        var pending = new Stack<uint>([1u]);
        while (pending.TryPop(out var pageNumber))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pageStart = (pageNumber - 1L) * pageSize;
            if (pageNumber == 0 || pageStart + pageSize > file.Length || !visited.Add(pageNumber))
            {
                continue;
            }

            file.Position = pageStart;
            await file.ReadExactlyAsync(page, cancellationToken);
            schemaBytes += MeasurePage(page, pageNumber == 1 ? DatabaseHeaderLength : 0, pending);
            if (schemaBytes > MaxSchemaBytes)
            {
                throw new InvalidDataException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"The GeoPackage's table definitions exceed the import limit of {MaxSchemaBytes:N0} bytes."));
            }
        }
    }

    private static int? ReadPageSize(FileStream file)
    {
        var header = new byte[DatabaseHeaderLength];
        if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
        {
            return null;
        }

        var stored = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(16));
        var pageSize = stored == 1 ? MaxPageSize : stored;
        return pageSize >= MinPageSize && int.IsPow2(pageSize) ? pageSize : null;
    }

    // Returns the bytes of the definitions on a leaf page and queues the children of an interior page.
    private static long MeasurePage(ReadOnlySpan<byte> page, int headerStart, Stack<uint> pending)
    {
        var header = page[headerStart..];
        var cellCount = BinaryPrimitives.ReadUInt16BigEndian(header[3..]);
        var isInterior = header[0] == InteriorTablePage;
        if (!isInterior && header[0] != LeafTablePage)
        {
            return 0;
        }

        var cellPointers = header[(isInterior ? InteriorPageHeaderLength : LeafPageHeaderLength)..];
        var definitionBytes = 0L;
        for (var cell = 0; cell < cellCount && (cell + 1) * sizeof(ushort) <= cellPointers.Length; cell++)
        {
            var cellStart = BinaryPrimitives.ReadUInt16BigEndian(cellPointers[(cell * sizeof(ushort))..]);
            if (cellStart > page.Length - sizeof(uint))
            {
                continue;
            }

            if (isInterior)
            {
                pending.Push(BinaryPrimitives.ReadUInt32BigEndian(page[cellStart..]));
            }
            else
            {
                definitionBytes += ReadVariableLengthInteger(page[cellStart..]);
            }
        }

        if (isInterior)
        {
            pending.Push(BinaryPrimitives.ReadUInt32BigEndian(header[8..]));
        }

        return definitionBytes;
    }

    // Big-endian groups of seven bits; no definition needs more than the first five.
    private static long ReadVariableLengthInteger(ReadOnlySpan<byte> data)
    {
        const int MaxGroups = 5;
        var value = 0L;
        for (var index = 0; index < Math.Min(MaxGroups, data.Length); index++)
        {
            value = (value << 7) | (uint)(data[index] & 0x7f);
            if ((data[index] & 0x80) == 0)
            {
                break;
            }
        }

        return value;
    }
}
