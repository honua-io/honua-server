// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;

namespace Honua.Db.Postgres.Features.FileImport;

// The .dbf header's record count, header length and record length must match its field descriptors and the
// bytes present, or the reader returns blank or shifted attribute values for every row past the damage.
internal sealed class DbfStructure
{
    internal const int FileHeaderLength = 32;
    private const int DescriptorLength = 32;
    private const int FieldNameLength = 11;
    private const byte HeaderTerminator = 0x0D;
    private const byte DecimalComma = (byte)',';
    private const int EndOfFileMarker = 0x1A;

    private DbfStructure(DbfHeader header, IReadOnlyList<DbfField> fields)
    {
        Header = header;
        Fields = fields;
    }

    public DbfHeader Header { get; }

    public int RecordCount => Header.RecordCount;

    public IReadOnlyList<DbfField> Fields { get; }

    public static DbfStructure Read(string dbfPath, Encoding encoding)
    {
        using var dbf = new FileStream(dbfPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        var header = ReadHeader(dbf);
        var fields = ReadFields(dbf, header, encoding);
        ValidateRecordCount(dbf, header);
        return new DbfStructure(header, fields);
    }

    // Numeric fields in which some value is written with a comma; the shapefile library would read "1,50" as 150.
    public IReadOnlyList<DbfField> FieldsWithCommas(string dbfPath, CancellationToken cancellationToken = default)
    {
        var numeric = Fields.Where(field => field.IsNumeric).ToList();
        if (numeric.Count == 0)
        {
            return [];
        }

        using var dbf = new FileStream(dbfPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        dbf.Position = Header.HeaderLength;
        var record = new byte[Header.RecordLength];
        var flagged = new List<DbfField>();
        for (var index = 0; index < Header.RecordCount && numeric.Count > 0; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            dbf.ReadExactly(record);
            for (var fieldIndex = numeric.Count - 1; fieldIndex >= 0; fieldIndex--)
            {
                if (record.AsSpan(numeric[fieldIndex].Offset, numeric[fieldIndex].Length).Contains(DecimalComma))
                {
                    flagged.Add(numeric[fieldIndex]);
                    numeric.RemoveAt(fieldIndex);
                }
            }
        }

        return flagged;
    }

    private static DbfHeader ReadHeader(FileStream dbf)
    {
        var bytes = new byte[FileHeaderLength];
        var read = dbf.ReadAtLeast(bytes, FileHeaderLength, throwOnEndOfStream: false);
        return ParseHeader(bytes.AsSpan(0, read), dbf.Length);
    }

    public static DbfHeader ParseHeader(ReadOnlySpan<byte> bytes, long fileLength)
    {
        if (bytes.Length < FileHeaderLength)
        {
            throw new InvalidDataException("The .dbf file is incomplete: it is shorter than its header.");
        }

        var recordCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        var header = new DbfHeader(
            recordCount > int.MaxValue ? -1 : (int)recordCount,
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]));
        if (header.RecordCount < 0 || header.HeaderLength <= FileHeaderLength || header.HeaderLength > fileLength || header.RecordLength < 1)
        {
            throw new InvalidDataException("The .dbf header is damaged: its record count, header length or record length is impossible.");
        }

        return header;
    }

    private static List<DbfField> ReadFields(FileStream dbf, DbfHeader header, Encoding encoding)
    {
        var descriptors = new byte[header.HeaderLength - FileHeaderLength];
        dbf.ReadExactly(descriptors);
        var fields = new List<DbfField>();
        var offset = 1;
        for (var start = 0; start + DescriptorLength <= descriptors.Length && descriptors[start] != HeaderTerminator; start += DescriptorLength)
        {
            var field = DbfField.Parse(descriptors.AsSpan(start, DescriptorLength), offset, encoding);
            fields.Add(field);
            offset += field.Length;
        }

        if (offset != header.RecordLength)
        {
            throw new InvalidDataException(
                $"The .dbf header is damaged: its fields take {offset:N0} bytes per record but it declares records of {header.RecordLength:N0} bytes.");
        }

        return fields;
    }

    private static void ValidateRecordCount(FileStream dbf, DbfHeader header)
    {
        var present = EnsureDeclaredRecordsPresent(header, dbf.Length);
        if (present > header.RecordCount && !EndsAfterDeclaredRecords(dbf, header))
        {
            throw new InvalidDataException(
                $"The .dbf file is damaged: its header declares {header.RecordCount:N0} records but the file holds {present:N0}.");
        }
    }

    // Returns the number of whole records a .dbf of the given length holds.
    public static long EnsureDeclaredRecordsPresent(DbfHeader header, long fileLength)
    {
        var present = (fileLength - header.HeaderLength) / header.RecordLength;
        if (present < header.RecordCount)
        {
            throw new InvalidDataException(
                $"The .dbf file is incomplete: its header declares {header.RecordCount:N0} records but only {present:N0} are present. "
                + "The file may have been cut off during copy.");
        }

        return present;
    }

    // Writers end the records with an end-of-file marker and may pad after it; only data past the declared
    // records without that marker means the header undercounts them.
    private static bool EndsAfterDeclaredRecords(FileStream dbf, DbfHeader header)
    {
        dbf.Position = header.HeaderLength + ((long)header.RecordCount * header.RecordLength);
        return dbf.ReadByte() == EndOfFileMarker;
    }

    internal readonly record struct DbfHeader(int RecordCount, int HeaderLength, int RecordLength);

    internal readonly record struct DbfField(string Name, char Type, int Offset)
    {
        public int Length { get; init; }

        public int DecimalCount { get; init; }

        public bool IsNumeric => Type is 'N' or 'F';

        public static DbfField Parse(ReadOnlySpan<byte> descriptor, int offset, Encoding encoding)
        {
            var nameBytes = descriptor[..FieldNameLength];
            var nameEnd = nameBytes.IndexOf((byte)0);
            return new DbfField(
                encoding.GetString(nameEnd >= 0 ? nameBytes[..nameEnd] : nameBytes).Trim(),
                (char)descriptor[11],
                offset)
            {
                Length = descriptor[16],
                DecimalCount = descriptor[17]
            };
        }
    }
}
