// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.Features.FileImport;

// The shapefile library sizes its buffers from the counts in each record header, so a few hundred bytes can
// claim gigabytes. Every record's declared size, part count and point count is checked against the bytes the
// file holds before the library reads it, part offsets must lie within the record's points, and the .shp, .shx
// and .dbf must agree on the number of records.
internal sealed class ShapefileStructure
{
    internal const int MainHeaderLength = 100;
    internal const int FileLengthOffset = 24;
    internal const int RecordHeaderLength = 8;
    private const int RecordHeadLength = 44;
    internal const int IndexEntryLength = 8;
    private const int ShpFileCode = 9994;
    private const int NullShape = 0;

    private static readonly FrozenDictionary<int, string> _shapeTypeNames = new Dictionary<int, string>
    {
        [NullShape] = "Null",
        [1] = "Point",
        [3] = "PolyLine",
        [5] = "Polygon",
        [8] = "MultiPoint",
        [11] = "PointZ",
        [13] = "PolyLineZ",
        [15] = "PolygonZ",
        [18] = "MultiPointZ",
        [21] = "PointM",
        [23] = "PolyLineM",
        [25] = "PolygonM",
        [28] = "MultiPointM",
        [31] = "MultiPatch"
    }.ToFrozenDictionary();

    private readonly string _shpPath;
    private readonly RecordOffsets _records;

    private ShapefileStructure(string shpPath, RecordOffsets records, DbfStructure dbf)
    {
        _shpPath = shpPath;
        _records = records;
        Dbf = dbf;
    }

    public DbfStructure Dbf { get; }

    public bool RecordHasCoordinates(int recordIndex)
        => recordIndex < _records.Count && _records.HasCoordinates(recordIndex);

    public IReadOnlyList<Coordinate[]> ReadRings(int recordIndex)
        => recordIndex < _records.Count ? ShapefileRings.Read(_shpPath, _records.ContentOffset(recordIndex)) : [];

    public static ShapefileStructure Validate(string shpPath, Encoding encoding, CancellationToken cancellationToken = default)
    {
        var dbf = DbfStructure.Read(Path.ChangeExtension(shpPath, ".dbf"), encoding);
        var records = ReadShapeRecords(shpPath, dbf.RecordCount, cancellationToken);
        ValidateIndex(Path.ChangeExtension(shpPath, ".shx"), records.Count);
        if (dbf.RecordCount != records.Count)
        {
            throw new InvalidDataException(
                $"The shapefile's parts disagree: the .shp file holds {records.Count:N0} shapes but the .dbf file holds "
                + $"{dbf.RecordCount:N0} attribute records. Export the shapefile again so all its files come from the same save.");
        }

        return new ShapefileStructure(shpPath, records, dbf);
    }

    private static RecordOffsets ReadShapeRecords(string shpPath, int attributeRecords, CancellationToken cancellationToken)
    {
        using var shp = new FileStream(shpPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        var fileShapeType = ReadMainHeader(shp);
        var records = new RecordOffsets((int)Math.Min(attributeRecords, shp.Length / (RecordHeaderLength + sizeof(int))));
        var head = new byte[RecordHeadLength];
        while (shp.Position < shp.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contentOffset = shp.Position + RecordHeaderLength;
            var record = ReadRecordHead(shp, records.Count + 1, head);
            ValidateRecord(record, fileShapeType);
            records.Add(contentOffset, record);
            ValidatePartStarts(shp, record);
            shp.Position = contentOffset + record.ContentLength;
        }

        return records;
    }

    private static void ValidatePartStarts(FileStream shp, ShapeRecord record)
    {
        if (record.Parts > 0 && ShapefileRings.ReadPartStarts(shp, record.Parts, record.Points) is null)
        {
            throw new InvalidDataException(
                $"The .shp file is damaged: record {record.Number:N0} has part offsets outside its {record.Points:N0} points.");
        }
    }

    private static int ReadMainHeader(FileStream shp)
    {
        var header = new byte[MainHeaderLength];
        if (shp.ReadAtLeast(header, MainHeaderLength, throwOnEndOfStream: false) < MainHeaderLength
            || BinaryPrimitives.ReadInt32BigEndian(header) != ShpFileCode)
        {
            throw new InvalidDataException("The .shp file is not a shapefile or its header is damaged.");
        }

        EnsureDeclaredLength(header, shp.Length);
        var shapeType = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32));
        return _shapeTypeNames.ContainsKey(shapeType)
            ? shapeType
            : throw new InvalidDataException($"The .shp header declares an unknown shape type ({shapeType}).");
    }

    public static void EnsureDeclaredLength(ReadOnlySpan<byte> mainHeader, long fileLength)
    {
        var declaredLength = 2L * BinaryPrimitives.ReadInt32BigEndian(mainHeader[FileLengthOffset..]);
        if (declaredLength != fileLength)
        {
            throw new InvalidDataException(declaredLength > fileLength
                ? $"The .shp file is incomplete: its header declares {declaredLength:N0} bytes but the file has {fileLength:N0}. The file may have been cut off during copy."
                : $"The .shp file is damaged: its header declares {declaredLength:N0} bytes but the file has {fileLength:N0}.");
        }
    }

    private static ShapeRecord ReadRecordHead(FileStream shp, int recordNumber, byte[] head)
    {
        var remaining = shp.Length - shp.Position;
        if (remaining < RecordHeaderLength || shp.ReadAtLeast(head.AsSpan(0, RecordHeaderLength), RecordHeaderLength, throwOnEndOfStream: false) < RecordHeaderLength)
        {
            throw Incomplete(recordNumber);
        }

        var contentLength = 2L * BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4));
        if (contentLength < 4 || contentLength > remaining - RecordHeaderLength)
        {
            throw contentLength > remaining - RecordHeaderLength && contentLength > 0
                ? new InvalidDataException(
                    $"The .shp file is damaged or incomplete: record {recordNumber:N0} declares {contentLength:N0} bytes but only {Math.Max(0, remaining - RecordHeaderLength):N0} remain.")
                : new InvalidDataException($"The .shp file is damaged: record {recordNumber:N0} declares an invalid length.");
        }

        var headLength = (int)Math.Min(contentLength, RecordHeadLength);
        shp.ReadExactly(head.AsSpan(0, headLength));
        return ShapeRecord.Parse(recordNumber, contentLength, head.AsSpan(0, headLength));
    }

    private static void ValidateRecord(ShapeRecord record, int fileShapeType)
    {
        if (record.ShapeType != NullShape && record.ShapeType != fileShapeType)
        {
            throw new InvalidDataException(
                $"The .shp file is damaged: record {record.Number:N0} holds a {ShapeTypeName(record.ShapeType)} "
                + $"but the file header declares {ShapeTypeName(fileShapeType)}.");
        }

        var required = record.RequiredContentLength();
        if (record.Parts < 0 || record.Points < 0 || required > record.ContentLength)
        {
            throw new InvalidDataException(
                $"The .shp file is damaged: record {record.Number:N0} declares {record.Points:N0} points in {record.Parts:N0} parts, "
                + $"more than its {record.ContentLength:N0} bytes can hold.");
        }
    }

    private static void ValidateIndex(string shxPath, int shapeCount)
    {
        if (!File.Exists(shxPath))
        {
            return;
        }

        var length = new FileInfo(shxPath).Length;
        var entries = (length - MainHeaderLength) / IndexEntryLength;
        if (length < MainHeaderLength || (length - MainHeaderLength) % IndexEntryLength != 0 || entries != shapeCount)
        {
            throw new InvalidDataException(
                $"The shapefile's parts disagree: the .shx index lists {Math.Max(0, entries):N0} records but the .shp file holds {shapeCount:N0}. "
                + "Export the shapefile again so all its files come from the same save.");
        }
    }

    private static string ShapeTypeName(int shapeType)
        => _shapeTypeNames.TryGetValue(shapeType, out var name) ? name : $"shape of unknown type {shapeType}";

    private static InvalidDataException Incomplete(int recordNumber)
        => new($"The .shp file is incomplete: record {recordNumber:N0} is cut off. The file may have been cut off during copy.");

    // Counts every shape record and keeps the position of those that have an attribute record. Positions are even
    // and a shapefile's length fits in 31 bits of two-byte words, so each is kept in one integer.
    private sealed class RecordOffsets(int capacity)
    {
        private readonly int[] _wordOffsets = new int[capacity];

        public int Count { get; private set; }

        public void Add(long contentOffset, ShapeRecord record)
        {
            if (Count < _wordOffsets.Length)
            {
                var words = checked((int)(contentOffset / 2));
                _wordOffsets[Count] = record.HasCoordinates ? words : ~words;
            }

            Count++;
        }

        public bool HasCoordinates(int recordIndex) => _wordOffsets[recordIndex] >= 0;

        public long ContentOffset(int recordIndex)
            => 2L * (HasCoordinates(recordIndex) ? _wordOffsets[recordIndex] : ~_wordOffsets[recordIndex]);
    }

    private readonly record struct ShapeRecord(int Number, int ShapeType, long ContentLength)
    {
        public int Parts { get; init; }

        public int Points { get; init; }

        public bool HasCoordinates => ShapeType != NullShape && (ShapeType is 1 or 11 or 21 || Points > 0);

        public static ShapeRecord Parse(int number, long contentLength, ReadOnlySpan<byte> head)
        {
            var shapeType = BinaryPrimitives.ReadInt32LittleEndian(head);
            if (!_shapeTypeNames.ContainsKey(shapeType))
            {
                throw new InvalidDataException($"The .shp file is damaged: record {number:N0} has an unknown shape type ({shapeType}).");
            }

            return shapeType switch
            {
                8 or 18 or 28 when head.Length >= 40 => new ShapeRecord(number, shapeType, contentLength)
                {
                    Points = BinaryPrimitives.ReadInt32LittleEndian(head[36..])
                },
                3 or 5 or 13 or 15 or 23 or 25 or 31 when head.Length >= RecordHeadLength => new ShapeRecord(number, shapeType, contentLength)
                {
                    Parts = BinaryPrimitives.ReadInt32LittleEndian(head[36..]),
                    Points = BinaryPrimitives.ReadInt32LittleEndian(head[40..])
                },
                _ => new ShapeRecord(number, shapeType, contentLength)
            };
        }

        private long ZSectionLength => ShapeType is 11 ? 8 : ShapeType is 13 or 15 or 18 or 31 ? 16 + (8L * Points) : 0;

        public long RequiredContentLength() => ZSectionLength + XySectionLength();

        private long XySectionLength() => ShapeType switch
        {
            NullShape => 4,
            1 or 11 or 21 => 20,
            8 or 18 or 28 => 40 + (16L * Points),
            31 => RecordHeadLength + (8L * Parts) + (16L * Points),
            _ => RecordHeadLength + (4L * Parts) + (16L * Points)
        };
    }
}
