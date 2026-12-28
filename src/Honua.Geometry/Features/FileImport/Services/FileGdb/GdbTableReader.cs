// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services.FileGdb;

internal sealed class GdbTableReader : IDisposable
{
    private const uint DeadBeefSentinel = 0xEFBEADDE; // little-endian 0xDEADBEEF
    private const byte GeometryHasMDomainFlag = 1 << 1;
    private const byte GeometryHasZDomainFlag = 1 << 2;

    private readonly BinaryReader _reader;
    private readonly string _tablePath;
    private readonly List<GdbField> _fields;
    private readonly int _nullBitmapSize;
    private readonly List<int> _nullableFieldIndices;
    private bool _disposed;

    public int Version { get; }

    public int RowCount { get; }

    public IReadOnlyList<GdbField> Fields => _fields;

    public bool UseUtf8Strings { get; private set; }

    public int FieldDescVersion { get; private set; }

    private GdbTableReader(string tablePath)
    {
        _tablePath = tablePath;
        _fields = new List<GdbField>();
        _nullableFieldIndices = new List<int>();

        var stream = new FileStream(tablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            _reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        // Any throw after this point must clean up _reader (which owns the
        // stream via leaveOpen:false).  Without this guard, caller code in
        // Open() has no way to Dispose() a half-constructed instance, so the
        // FileStream would remain open until finalisation.
        try
        {
            // Parse file header (40 bytes).
            Version = _reader.ReadInt32(); // bytes 0-3: signature/version
            if (Version is not (3 or 4))
            {
                throw new InvalidDataException($"Unsupported FileGDB table version: {Version}. Expected 3 or 4.");
            }

            var version3RowCount = _reader.ReadInt32(); // bytes 4-7: numValidRows in version 3, a flag in version 4
            _reader.ReadBytes(8); // bytes 8-15
            var version4RowCount = _reader.ReadInt64(); // bytes 16-23: numValidRows in version 4
            _reader.ReadBytes(8); // bytes 24-31: file size
            var rowCount = Version == 4 ? version4RowCount : version3RowCount;
            if (rowCount is < 0 or > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"FileGDB table has an invalid numValidRows value ({rowCount}). The file is malformed.");
            }

            RowCount = (int)rowCount;

            var fieldDescOffset = _reader.ReadInt64(); // bytes 32-39

            // Guard against a crafted offset that would cause an IOException
            // (negative seek) or silent seek-past-EOF with a later read throwing
            // EndOfStreamException — both would otherwise escape the
            // InvalidDataException-only catches in FileGdbReader.
            if (fieldDescOffset < 0 || fieldDescOffset >= stream.Length)
            {
                throw new InvalidDataException(
                    $"FileGDB table has an invalid field-description offset ({fieldDescOffset}). " +
                    "The file is malformed.");
            }

            // Seek to field description section and parse fields.
            stream.Seek(fieldDescOffset, SeekOrigin.Begin);
            ParseFieldDescriptions();

            // Compute null bitmap size: count nullable fields.
            for (var i = 0; i < _fields.Count; i++)
            {
                if (_fields[i].IsNullable)
                {
                    _nullableFieldIndices.Add(i);
                }
            }

            _nullBitmapSize = (_nullableFieldIndices.Count + 7) / 8;
        }
        catch
        {
            _reader.Dispose();
            throw;
        }
    }

    public static GdbTableReader Open(string tablePath)
    {
        return new GdbTableReader(tablePath);
    }

    public GdbGeometryDef? GetGeometryDef()
    {
        for (var i = 0; i < _fields.Count; i++)
        {
            if (_fields[i].FieldType == GdbFieldType.Geometry)
            {
                return _fields[i].GeometryDef;
            }
        }

        return null;
    }

    internal void EnsureRowIndexPresent()
    {
        if (RowCount == 0)
        {
            return;
        }

        if (ValidateRowIndexPath() is not { } indexPath)
        {
            return;
        }

        using var indexStream = OpenRowIndexStream(indexPath);
        _ = GdbRowIndex.Read(indexStream, Version, maxEntries: null);
    }

    private static FileStream OpenRowIndexStream(string indexPath)
        => new(indexPath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = 4096,
            Options = FileOptions.SequentialScan
        });

    private string? ValidateRowIndexPath()
    {
        var indexPath = Path.ChangeExtension(_tablePath, ".gdbtablx");
        if (!File.Exists(indexPath))
        {
            return RowCount == 0 ? null : throw GdbRowIndex.Missing();
        }

        if (new FileInfo(indexPath).Length < GdbRowIndex.HeaderLength)
        {
            return RowCount == 0 ? null : throw GdbRowIndex.EndsTooEarly();
        }

        return indexPath;
    }

    public IEnumerable<Dictionary<string, object?>> ReadRows(
        int? maxEntries = null,
        CancellationToken cancellationToken = default)
    {
        if (ValidateRowIndexPath() is not { } indexPath)
        {
            yield break;
        }

        using var indexStream = OpenRowIndexStream(indexPath);

        var index = GdbRowIndex.Read(indexStream, Version, maxEntries);
        var entrySize = index.OffsetSize;
        indexStream.Seek(GdbRowIndex.HeaderLength, SeekOrigin.Begin);
        var tableStream = _reader.BaseStream;
        var tableLength = tableStream.Length;
        var deletedSentinel = (1L << (entrySize * 8)) - 1;
        var seenOffsets = new GdbRowOffsetSet(tableLength);
        long totalRowBytesRead = 0;
        var entryBuffer = new byte[6];

        foreach (var objectId in index.StoredObjectIds())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryReadExact(indexStream, entryBuffer.AsSpan(0, entrySize)))
            {
                yield break;
            }

            // Read row offset as a multi-byte little-endian value.
            long rowOffset = 0;
            for (var b = 0; b < entrySize; b++)
            {
                rowOffset |= (long)entryBuffer[b] << (b * 8);
            }

            if (rowOffset == 0 || rowOffset == deletedSentinel)
            {
                continue; // Deleted row.
            }

            if (rowOffset < 40 || rowOffset > tableLength - sizeof(int))
            {
                throw new InvalidDataException("FileGDB table index contains an out-of-bounds row offset.");
            }

            if (!seenOffsets.Add(rowOffset))
            {
                throw new InvalidDataException("FileGDB table index contains duplicate row offsets.");
            }

            var remainingTableBudget = tableLength - totalRowBytesRead;
            if (remainingTableBudget < sizeof(int))
            {
                throw new InvalidDataException(
                    "FileGDB table index row data exceeds table file size (overlapping row offsets).");
            }

            var row = ReadRow(tableStream, rowOffset, objectId, remainingTableBudget, out var rowBytesConsumed);
            totalRowBytesRead += Math.Max(sizeof(int), rowBytesConsumed);
            if (totalRowBytesRead > tableLength)
            {
                throw new InvalidDataException(
                    "FileGDB table index row data exceeds table file size (overlapping row offsets).");
            }

            if (row != null)
            {
                yield return row;
            }
        }
    }

    private Dictionary<string, object?>? ReadRow(
        Stream tableStream,
        long offset,
        int objectId,
        long remainingTableBudget,
        out long rowBytesConsumed)
    {
        rowBytesConsumed = 0;
        if (offset < 0 || offset > tableStream.Length - sizeof(int))
        {
            return null;
        }

        tableStream.Seek(offset, SeekOrigin.Begin);

        Span<byte> rowSizeBuffer = stackalloc byte[sizeof(int)];
        if (!TryReadExact(tableStream, rowSizeBuffer))
        {
            return null;
        }

        var rowSize = BinaryPrimitives.ReadInt32LittleEndian(rowSizeBuffer);
        // Hard cap at 256 MiB per row — FileGDB rows are tens of KB in practice;
        // anything larger is a malformed file and would make the subsequent
        // tableStream.Length subtraction underflow for very large claimed sizes.
        const int MaxRowSizeBytes = 256 * 1024 * 1024;
        if (rowSize <= 0 || rowSize > MaxRowSizeBytes)
        {
            return null;
        }

        // Safe form: add on the left, compare without subtraction risk.
        var totalBytes = (long)sizeof(int) + rowSize;
        if (offset + totalBytes > tableStream.Length)
        {
            return null;
        }

        if (totalBytes > remainingTableBudget)
        {
            throw new InvalidDataException(
                "FileGDB table index row data exceeds table file size (overlapping row offsets).");
        }

        rowBytesConsumed = totalBytes;
        var rentedBuffer = ArrayPool<byte>.Shared.Rent(rowSize);
        try
        {
            var rowData = rentedBuffer.AsSpan(0, rowSize);
            if (!TryReadExact(tableStream, rowData))
            {
                return null;
            }

            return ReadRow(rowData, objectId);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedBuffer);
        }
    }

    private Dictionary<string, object?>? ReadRow(ReadOnlySpan<byte> rowData, int objectId)
    {
        var result = new Dictionary<string, object?>(_fields.Count);

        // Read null bitmap.
        if (_nullBitmapSize > rowData.Length)
        {
            return null;
        }

        var nullBitmap = rowData[.._nullBitmapSize];
        var pos = _nullBitmapSize;

        var nullableIndex = 0;

        for (var fieldIndex = 0; fieldIndex < _fields.Count; fieldIndex++)
        {
            var field = _fields[fieldIndex];

            // ObjectID is not stored in row data; it's implied from the index.
            if (field.FieldType == GdbFieldType.ObjectId)
            {
                result[field.Name] = objectId;
                continue;
            }

            // Check null bitmap for nullable fields.
            var isNull = false;
            if (field.IsNullable)
            {
                var byteIndex = nullableIndex / 8;
                var bitIndex = nullableIndex % 8;
                isNull = byteIndex < nullBitmap.Length && (nullBitmap[byteIndex] & (1 << bitIndex)) != 0;
                nullableIndex++;
            }

            if (isNull)
            {
                result[field.Name] = null;
                continue;
            }

            var value = ReadFieldValue(field, rowData, ref pos);
            result[field.Name] = value;
        }

        return result;
    }

    private static bool TryReadExact(Stream stream, Span<byte> buffer)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = stream.Read(buffer[totalRead..]);
            if (read == 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }

    private object? ReadFieldValue(GdbField field, ReadOnlySpan<byte> rowData, ref int pos)
    {
        if (pos >= rowData.Length)
        {
            return null;
        }

        switch (field.FieldType)
        {
            case GdbFieldType.Int16:
                if (2 > rowData.Length - pos) return null;
                var i16 = BitConverter.ToInt16(rowData[pos..]);
                pos += 2;
                return (int)i16;

            case GdbFieldType.Int32:
                if (4 > rowData.Length - pos) return null;
                var i32 = BitConverter.ToInt32(rowData[pos..]);
                pos += 4;
                return i32;

            case GdbFieldType.Float32:
                if (4 > rowData.Length - pos) return null;
                var f32 = BitConverter.ToSingle(rowData[pos..]);
                pos += 4;
                return (double)f32;

            case GdbFieldType.Float64:
                if (8 > rowData.Length - pos) return null;
                var f64 = BitConverter.ToDouble(rowData[pos..]);
                pos += 8;
                return f64;

            case GdbFieldType.String:
                var strRead = UseUtf8Strings
                    ? ReadUtf8StringValue(rowData, pos)
                    : ReadUtf16StringValue(rowData, pos);
                pos = strRead.NextPosition;
                return strRead.Value;

            case GdbFieldType.DateTime:
                if (8 > rowData.Length - pos) return null;
                var days = BitConverter.ToDouble(rowData[pos..]);
                pos += 8;
                return ConvertFileGdbDateTime(days);

            case GdbFieldType.Geometry when GeometryOverrunsRow(rowData, pos):
                pos = rowData.Length;
                return GdbTruncatedGeometry.Instance;

            case GdbFieldType.Geometry:
            case GdbFieldType.Binary:
                var blobRead = ReadBlobField(rowData, pos);
                pos = blobRead.NextPosition;
                return blobRead.Value;

            case GdbFieldType.Uuid:
            case GdbFieldType.GlobalId:
                if (16 > rowData.Length - pos) return null;
                var guidBytes = rowData.Slice(pos, 16).ToArray();
                pos += 16;
                return FormatGuid(guidBytes);

            case GdbFieldType.Xml:
                var xmlRead = ReadUtf8StringValue(rowData, pos);
                pos = xmlRead.NextPosition;
                return xmlRead.Value;

            case GdbFieldType.Int64:
                if (8 > rowData.Length - pos) return null;
                var i64 = BitConverter.ToInt64(rowData[pos..]);
                pos += 8;
                return i64;

            case GdbFieldType.DateOnly:
                if (8 > rowData.Length - pos) return null;
                var dateDays = BitConverter.ToDouble(rowData[pos..]);
                pos += 8;
                return ConvertFileGdbDate(dateDays);

            case GdbFieldType.TimeOnly:
                if (8 > rowData.Length - pos) return null;
                var dtVal = BitConverter.ToDouble(rowData[pos..]);
                pos += 8;
                return ConvertFileGdbDateTime(dtVal);

            case GdbFieldType.DateTimeOffset:
                var dtoRead = ReadDateTimeOffsetValue(rowData, pos);
                pos = dtoRead.NextPosition;
                return dtoRead.Value;

            default:
                return null;
        }
    }

    private static BoundedFieldRead<DateTimeOffset?> ReadDateTimeOffsetValue(ReadOnlySpan<byte> rowData, int pos)
    {
        if (10 > rowData.Length - pos)
        {
            return new BoundedFieldRead<DateTimeOffset?>(null, rowData.Length);
        }

        var dtoDays = BitConverter.ToDouble(rowData[pos..]);
        var offsetMinutes = BitConverter.ToInt16(rowData[(pos + 8)..]);
        return new BoundedFieldRead<DateTimeOffset?>(
            ConvertFileGdbDateTimeOffset(dtoDays, offsetMinutes),
            pos + 10);
    }

    internal static BoundedFieldRead<string> ReadUtf8StringValue(ReadOnlySpan<byte> data, int pos)
    {
        var slice = ReadBoundedSlice(data, pos);
        var value = slice.Length > 0 ? Encoding.UTF8.GetString(data.Slice(slice.Start, slice.Length)) : null;
        return new BoundedFieldRead<string>(value, slice.NextPosition);
    }

    internal static BoundedFieldRead<string> ReadUtf16StringValue(ReadOnlySpan<byte> data, int pos)
    {
        var slice = ReadBoundedSlice(data, pos);
        var value = slice.Length > 0 ? Encoding.Unicode.GetString(data.Slice(slice.Start, slice.Length)) : null;
        return new BoundedFieldRead<string>(value, slice.NextPosition);
    }

    internal static BoundedFieldRead<byte[]> ReadBlobField(ReadOnlySpan<byte> data, int pos)
    {
        var slice = ReadBoundedSlice(data, pos);
        var value = slice.Length > 0 ? data.Slice(slice.Start, slice.Length).ToArray() : null;
        return new BoundedFieldRead<byte[]>(value, slice.NextPosition);
    }

    // A geometry whose declared length runs past its row is a damaged shape, not an empty one.
    private static bool GeometryOverrunsRow(ReadOnlySpan<byte> data, int pos)
    {
        var cursor = pos;
        var declaredLength = GdbVarInt.ReadVarUInt(data, ref cursor);
        return declaredLength > (ulong)(data.Length - cursor);
    }

    private static BoundedFieldSlice ReadBoundedSlice(ReadOnlySpan<byte> data, int pos)
    {
        var cursor = pos;
        var rawLength = GdbVarInt.ReadVarUInt(data, ref cursor);
        if (rawLength == 0)
        {
            return new BoundedFieldSlice(cursor, 0, cursor);
        }

        var remaining = data.Length - cursor;
        if (rawLength > (ulong)remaining)
        {
            return new BoundedFieldSlice(cursor, 0, data.Length);
        }

        var byteCount = (int)rawLength;
        return new BoundedFieldSlice(cursor, byteCount, cursor + byteCount);
    }

    internal readonly record struct BoundedFieldRead<T>(T? Value, int NextPosition);

    private readonly record struct BoundedFieldSlice(int Start, int Length, int NextPosition);

    private static string FormatGuid(byte[] bytes)
    {
        // FileGDB stores GUIDs in mixed-endian format (same as COM/OLE).
        return new Guid(bytes).ToString("B").ToUpperInvariant();
    }

    internal static DateOnly? ConvertFileGdbDate(double fileGdbDays)
        => ConvertFileGdbDateTime(fileGdbDays) is { } dateTime ? DateOnly.FromDateTime(dateTime) : null;

    internal static DateTimeOffset? ConvertFileGdbDateTimeOffset(double fileGdbDays, short offsetMinutes)
    {
        if (Math.Abs(offsetMinutes) > 14 * 60)
        {
            return null;
        }

        return ConvertFileGdbDateTime(fileGdbDays) is { } dateTime
            ? new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified), TimeSpan.FromMinutes(offsetMinutes))
            : null;
    }

    private static DateTime? ConvertFileGdbDateTime(double fileGdbDays)
    {
        if (double.IsNaN(fileGdbDays) || double.IsInfinity(fileGdbDays))
        {
            return null;
        }

        // FileGDB date epoch: December 30, 1899 00:00:00 (OLE Automation date).
        // FromOADate throws ArgumentException for out-of-range values; untrusted geodatabase
        // input can legitimately contain a corrupt/out-of-range date, so treat it as absent.
        try
        {
            return DateTime.FromOADate(fileGdbDays);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private void ParseFieldDescriptions()
    {
        var fieldDescSize = _reader.ReadInt32(); // Size of field description (excluding this int32).
        _ = fieldDescSize; // Not needed for parsing; read only to advance the stream position.
        FieldDescVersion = _reader.ReadInt32(); // Version (3 or 4).

        if (FieldDescVersion < 3)
        {
            throw new InvalidDataException($"Unsupported field description version: {FieldDescVersion}.");
        }

        var layerFlags = _reader.ReadUInt32();
        // Bits 0-7: layer geometry type (used by the layer, not individual fields).
        // Bit 8: if set, string field values in row data are stored as UTF-8 instead of UTF-16.
        // Bit 30: layer has M values.
        // Bit 31: layer has Z values.
        UseUtf8Strings = (layerFlags & 0x100) != 0;
        var layerHasZ = (layerFlags & 0x80000000) != 0;
        var layerHasM = (layerFlags & 0x40000000) != 0;

        var fieldCount = _reader.ReadUInt16();

        for (var i = 0; i < fieldCount; i++)
        {
            var field = ReadFieldDescriptor(layerHasZ, layerHasM);
            _fields.Add(field);
        }
    }

    private GdbField ReadFieldDescriptor(bool layerHasZ, bool layerHasM)
    {
        // Field name (UTF-16LE).
        var nameCharCount = _reader.ReadByte();
        var nameBytes = _reader.ReadBytes(nameCharCount * 2);
        var name = Encoding.Unicode.GetString(nameBytes);

        // Field alias (UTF-16LE).
        var aliasCharCount = _reader.ReadByte();
        var alias = string.Empty;
        if (aliasCharCount > 0)
        {
            var aliasBytes = _reader.ReadBytes(aliasCharCount * 2);
            alias = Encoding.Unicode.GetString(aliasBytes);
        }

        var fieldType = (GdbFieldType)_reader.ReadByte();

        return fieldType switch
        {
            GdbFieldType.ObjectId => ReadObjectIdField(name, alias, fieldType),
            GdbFieldType.Geometry => ReadGeometryField(name, alias, layerHasZ, layerHasM),
            GdbFieldType.String => ReadStringField(name, alias),
            _ => ReadGenericField(name, alias, fieldType),
        };
    }

    private GdbField ReadObjectIdField(string name, string alias, GdbFieldType fieldType)
    {
        var width = _reader.ReadByte();
        var flags = _reader.ReadByte();
        _ = width;
        _ = flags;

        return new GdbField
        {
            Name = name,
            Alias = alias,
            FieldType = fieldType,
            IsNullable = false, // ObjectID is never nullable.
        };
    }

    private GdbField ReadStringField(string name, string alias)
    {
        var maxLength = _reader.ReadInt32();
        var flags = _reader.ReadByte();
        var isNullable = (flags & 1) != 0;

        // Has default value (bit 2).
        if ((flags & 4) != 0)
        {
            SkipDefaultValue();
        }

        return new GdbField
        {
            Name = name,
            Alias = alias,
            FieldType = GdbFieldType.String,
            IsNullable = isNullable,
            MaxLength = maxLength,
        };
    }

    private GdbField ReadGeometryField(string name, string alias, bool layerHasZ, bool layerHasM)
    {
        var unknownByte = _reader.ReadByte();
        var flags = _reader.ReadByte();
        var isNullable = (flags & 1) != 0;
        _ = unknownByte;

        // WKT spatial reference (stored as UTF-16LE).
        var wktByteLen = _reader.ReadUInt16();
        string? wkt = null;
        if (wktByteLen > 0)
        {
            var wktBytes = _reader.ReadBytes(wktByteLen);
            wkt = Encoding.Unicode.GetString(wktBytes);
        }

        // Bit 0 is set for every geometry field, whatever its dimensions. M precedes Z throughout the descriptor.
        var geomFlags = _reader.ReadByte();
        var hasM = (geomFlags & GeometryHasMDomainFlag) != 0;
        var hasZ = (geomFlags & GeometryHasZDomainFlag) != 0;

        // XY origin and scale.
        var xOrigin = _reader.ReadDouble();
        var yOrigin = _reader.ReadDouble();
        var xyScale = _reader.ReadDouble();
        GdbGeometryReader.ValidateOriginAndScale(xOrigin, xyScale, "X");
        GdbGeometryReader.ValidateOriginAndScale(yOrigin, xyScale, "Y");

        double mOrigin = 0, mScale = 1;
        if (hasM)
        {
            mOrigin = _reader.ReadDouble();
            mScale = _reader.ReadDouble();
            GdbGeometryReader.ValidateOriginAndScale(mOrigin, mScale, "M");
        }

        double zOrigin = 0, zScale = 1;
        if (hasZ)
        {
            zOrigin = _reader.ReadDouble();
            zScale = _reader.ReadDouble();
            GdbGeometryReader.ValidateOriginAndScale(zOrigin, zScale, "Z");
        }

        // Tolerances (field desc version >= 3).
        double xyTolerance = 0;
        if (FieldDescVersion >= 3)
        {
            xyTolerance = _reader.ReadDouble();
            if (hasM) _reader.ReadDouble(); // M tolerance.
            if (hasZ) _reader.ReadDouble(); // Z tolerance.
        }

        // Extent: xmin, ymin, xmax, ymax.
        _reader.ReadDouble(); // xmin
        _reader.ReadDouble(); // ymin
        _reader.ReadDouble(); // xmax
        _reader.ReadDouble(); // ymax

        // Z extent (present when the layer stores Z values).
        if (layerHasZ)
        {
            _reader.ReadDouble(); // zmin
            _reader.ReadDouble(); // zmax
        }

        // M extent (present when the layer stores M values).
        if (layerHasM)
        {
            _reader.ReadDouble(); // mmin
            _reader.ReadDouble(); // mmax
        }

        // Spatial grid info.
        var numGrids = _reader.ReadByte();
        for (var g = 0; g < numGrids; g++)
        {
            _reader.ReadDouble(); // grid size
        }

        // Version >= 4: extra spatial index data.
        if (FieldDescVersion >= 4)
        {
            var extraCount = _reader.ReadInt32();
            for (var e = 0; e < extraCount; e++)
            {
                _reader.ReadDouble();
            }
        }

        var srid = DetectSridFromWkt(wkt);

        return new GdbField
        {
            Name = name,
            Alias = alias,
            FieldType = GdbFieldType.Geometry,
            IsNullable = isNullable,
            GeometryDef = new GdbGeometryDef
            {
                WktSpatialReference = wkt,
                Srid = srid,
                XOrigin = xOrigin,
                YOrigin = yOrigin,
                XYScale = xyScale,
                ZOrigin = zOrigin,
                ZScale = zScale,
                MOrigin = mOrigin,
                MScale = mScale,
                XYTolerance = xyTolerance,
                HasZ = hasZ,
                HasM = hasM,
            },
        };
    }

    private GdbField ReadGenericField(string name, string alias, GdbFieldType fieldType)
    {
        var width = _reader.ReadByte();
        var flags = _reader.ReadByte();
        var isNullable = (flags & 1) != 0;
        _ = width;

        // Types that support default values: Int16, Int32, Float32, Float64, DateTime.
        // Types that do NOT read defaults: Binary, Uuid, GlobalId, Xml, Raster.
        var supportsDefault = fieldType is
            GdbFieldType.Int16 or
            GdbFieldType.Int32 or
            GdbFieldType.Float32 or
            GdbFieldType.Float64 or
            GdbFieldType.DateTime or
            GdbFieldType.Int64 or
            GdbFieldType.DateOnly or
            GdbFieldType.TimeOnly or
            GdbFieldType.DateTimeOffset;

        if (supportsDefault && (flags & 4) != 0)
        {
            SkipDefaultValue();
        }

        return new GdbField
        {
            Name = name,
            Alias = alias,
            FieldType = fieldType,
            IsNullable = isNullable,
        };
    }

    private void SkipDefaultValue()
    {
        var length = GdbVarInt.ReadVarUInt(_reader);
        var stream = _reader.BaseStream;
        if (length > (ulong)(stream.Length - stream.Position))
        {
            throw new InvalidDataException("FileGDB field has a default value that is longer than its table file. The file is malformed.");
        }

        stream.Seek((long)length, SeekOrigin.Current);
    }

    internal static int DetectSridFromWkt(string? wkt)
    {
        if (string.IsNullOrWhiteSpace(wkt))
        {
            return 0;
        }

        var crs = WktCrsScope.ToHorizontalCrs(wkt);
        if (WktCrsScope.DeclaredEpsgCode(crs) is { } declared)
        {
            return declared;
        }

        // Only the exact names count: a longer one such as GCS_North_American_1983_HARN is another datum.
        if (WktCrsScope.StartsWithKeyword(crs, "GEOGCS"))
        {
            if (WktCrsScope.ContainsQuotedName(crs, "GCS_WGS_1984") || WktCrsScope.ContainsQuotedName(crs, "D_WGS_1984"))
            {
                return 4326;
            }

            if (WktCrsScope.ContainsQuotedName(crs, "GCS_North_American_1983") || WktCrsScope.ContainsQuotedName(crs, "D_North_American_1983"))
            {
                return 4269;
            }
        }

        return 0;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _reader.Dispose();
            _disposed = true;
        }
    }
}
