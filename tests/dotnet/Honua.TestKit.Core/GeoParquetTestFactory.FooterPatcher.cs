// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;

namespace Honua.TestKit;

public static partial class GeoParquetTestFactory
{
    private static byte[] InjectNativeGeospatialLogicalType(
        byte[] parquetBytes,
        string targetColumnName,
        GeoParquet2Options options)
    {
        var footerLengthOffset = parquetBytes.Length - 8;
        var footerLength = BinaryPrimitives.ReadInt32LittleEndian(parquetBytes.AsSpan(footerLengthOffset, 4));
        var footerStart = footerLengthOffset - footerLength;
        var footer = parquetBytes[footerStart..(footerStart + footerLength)];

        var (insertOffset, lastFieldId) = FindSchemaElementStop(footer, targetColumnName);
        var logicalTypeField = EncodeLogicalTypeField(lastFieldId, options);

        var patchedFooterLength = footerLength + logicalTypeField.Length;
        var output = new byte[parquetBytes.Length + logicalTypeField.Length];
        parquetBytes.AsSpan(0, footerStart + insertOffset).CopyTo(output);
        logicalTypeField.CopyTo(output.AsSpan(footerStart + insertOffset));
        parquetBytes.AsSpan(footerStart + insertOffset, footerLength - insertOffset)
            .CopyTo(output.AsSpan(footerStart + insertOffset + logicalTypeField.Length));
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(output.Length - 8, 4), patchedFooterLength);
        "PAR1"u8.CopyTo(output.AsSpan(output.Length - 4, 4));
        return output;
    }

    private static byte[] EncodeLogicalTypeField(short lastFieldId, GeoParquet2Options options)
    {
        using var buffer = new MemoryStream();
        WriteFieldHeader(buffer, new FieldHeaderSpec(lastFieldId, 10, 12));
        if (options.IsGeography)
        {
            WriteGeographyLogicalType(buffer, options);
        }
        else
        {
            WriteGeometryLogicalType(buffer, options);
        }

        buffer.WriteByte(0);
        return buffer.ToArray();
    }

    private static void WriteGeometryLogicalType(MemoryStream buffer, GeoParquet2Options options)
    {
        WriteFieldHeader(buffer, new FieldHeaderSpec(0, 17, 12));
        if (options.ParquetCrs is not null)
        {
            WriteFieldHeader(buffer, new FieldHeaderSpec(0, 1, 8));
            WriteCompactString(buffer, options.ParquetCrs);
        }

        buffer.WriteByte(0);
    }

    private static void WriteGeographyLogicalType(MemoryStream buffer, GeoParquet2Options options)
    {
        WriteFieldHeader(buffer, new FieldHeaderSpec(0, 18, 12));
        short geoFieldId = 0;
        if (options.ParquetCrs is not null)
        {
            WriteFieldHeader(buffer, new FieldHeaderSpec(geoFieldId, 1, 8));
            WriteCompactString(buffer, options.ParquetCrs);
            geoFieldId = 1;
        }
        if (options.GeographyAlgorithm is { } algorithm)
        {
            WriteFieldHeader(buffer, new FieldHeaderSpec(geoFieldId, 2, 5));
            WriteZigZagVarInt32(buffer, algorithm);
        }

        buffer.WriteByte(0);
    }

    private readonly record struct FieldHeaderSpec(short LastFieldId, short FieldId, byte CompactType);

    private static void WriteFieldHeader(MemoryStream stream, FieldHeaderSpec spec)
    {
        var delta = spec.FieldId - spec.LastFieldId;
        if (delta is > 0 and <= 15)
        {
            stream.WriteByte((byte)((delta << 4) | spec.CompactType));
            return;
        }

        stream.WriteByte(spec.CompactType);
        WriteZigZagVarInt32(stream, spec.FieldId);
    }

    private static void WriteCompactString(MemoryStream stream, string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        WriteVarUInt32(stream, (uint)utf8.Length);
        stream.Write(utf8, 0, utf8.Length);
    }

    private static void WriteZigZagVarInt32(MemoryStream stream, int value)
        => WriteVarUInt32(stream, (uint)((value << 1) ^ (value >> 31)));

    private static void WriteVarUInt32(MemoryStream stream, uint value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    private static (int StopOffset, short LastFieldId) FindSchemaElementStop(
        byte[] footer,
        string targetColumnName)
    {
        var cursor = new CompactFooterCursor(footer);
        short lastFieldId = 0;
        while (cursor.ReadFieldHeader(lastFieldId) is { } field)
        {
            lastFieldId = field.Id;
            if (field.Id == 2 && field.Type == 9)
            {
                return FindNamedSchemaElementStop(cursor, targetColumnName);
            }

            cursor.SkipValue(field.Type);
        }

        throw new InvalidOperationException($"Parquet schema element '{targetColumnName}' was not found in footer.");
    }

    private static (int StopOffset, short LastFieldId) FindNamedSchemaElementStop(
        CompactFooterCursor cursor,
        string targetColumnName)
    {
        var count = cursor.ReadListCount();
        for (var i = 0; i < count; i++)
        {
            var name = string.Empty;
            short elemLastField = 0;
            while (cursor.ReadFieldHeader(elemLastField) is { } elemField)
            {
                elemLastField = elemField.Id;
                if (elemField.Id == 4 && elemField.Type == 8)
                {
                    name = cursor.ReadString();
                }
                else
                {
                    cursor.SkipValue(elemField.Type);
                }
            }

            if (string.Equals(name, targetColumnName, StringComparison.Ordinal))
            {
                return (cursor.Position - 1, elemLastField);
            }
        }

        throw new InvalidOperationException($"Parquet schema element '{targetColumnName}' was not found in footer.");
    }

    private readonly record struct CompactField(short Id, byte Type);

    private sealed class CompactFooterCursor(byte[] buffer)
    {
        private readonly byte[] _buffer = buffer;
        public int Position { get; private set; }

        public CompactField? ReadFieldHeader(short lastFieldId)
        {
            var header = _buffer[Position++];
            if (header == 0)
            {
                return null;
            }

            var fieldType = (byte)(header & 0x0F);
            var delta = (header >> 4) & 0x0F;
            var fieldId = delta != 0 ? (short)(lastFieldId + delta) : (short)ReadZigZagInt32();
            return new CompactField(fieldId, fieldType);
        }

        public int ReadListCount()
        {
            var header = _buffer[Position++];
            var count = (header >> 4) & 0x0F;
            return count == 15 ? checked((int)ReadVarUInt32()) : count;
        }

        public string ReadString()
        {
            var length = checked((int)ReadVarUInt32());
            var text = Encoding.UTF8.GetString(_buffer, Position, length);
            Position += length;
            return text;
        }

        public void SkipValue(byte fieldType)
        {
            if (TrySkipScalar(fieldType))
            {
                return;
            }

            SkipComposite(fieldType);
        }

        private bool TrySkipScalar(byte fieldType)
        {
            switch (fieldType)
            {
                case 1:
                case 2:
                    return true;
                case 3:
                    Position += 1;
                    return true;
                case 4:
                case 5:
                    _ = ReadVarUInt32();
                    return true;
                case 6:
                    _ = ReadVarUInt64();
                    return true;
                case 7:
                    Position += 8;
                    return true;
                case 8:
                    Position += checked((int)ReadVarUInt32());
                    return true;
                case 13:
                    Position += 16;
                    return true;
                default:
                    return false;
            }
        }

        private void SkipComposite(byte fieldType)
        {
            if (fieldType is 9 or 10)
            {
                SkipCollection();
                return;
            }
            if (fieldType == 11)
            {
                SkipMap();
                return;
            }
            if (fieldType == 12)
            {
                short nestedLast = 0;
                while (ReadFieldHeader(nestedLast) is { } nested)
                {
                    nestedLast = nested.Id;
                    SkipValue(nested.Type);
                }
                return;
            }

            throw new InvalidDataException($"Unsupported Thrift compact type {fieldType}.");
        }

        private void SkipCollection()
        {
            var header = _buffer[Position++];
            var elemType = (byte)(header & 0x0F);
            var count = (header >> 4) & 0x0F;
            if (count == 15)
            {
                count = checked((int)ReadVarUInt32());
            }

            for (var i = 0; i < count; i++)
            {
                SkipCollectionItem(elemType);
            }
        }

        private void SkipMap()
        {
            var mapCount = checked((int)ReadVarUInt32());
            if (mapCount == 0)
            {
                return;
            }

            var kv = _buffer[Position++];
            var kType = (byte)((kv >> 4) & 0x0F);
            var vType = (byte)(kv & 0x0F);
            for (var i = 0; i < mapCount; i++)
            {
                SkipCollectionItem(kType);
                SkipCollectionItem(vType);
            }
        }

        private void SkipCollectionItem(byte itemType)
        {
            if (itemType is 1 or 2)
            {
                Position += 1;
                return;
            }

            SkipValue(itemType);
        }

        private int ReadZigZagInt32()
        {
            var encoded = ReadVarUInt32();
            return (int)((encoded >> 1) ^ (uint)-(int)(encoded & 1));
        }

        private uint ReadVarUInt32()
        {
            uint result = 0;
            var shift = 0;
            while (true)
            {
                var b = _buffer[Position++];
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
        }

        private ulong ReadVarUInt64()
        {
            ulong result = 0;
            var shift = 0;
            while (true)
            {
                var b = _buffer[Position++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
        }
    }
}
