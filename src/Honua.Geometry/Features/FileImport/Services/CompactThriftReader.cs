// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Core.Features.FileImport.Services;

internal enum CompactThriftType : byte
{
    Stop = 0,
    BooleanTrue = 1,
    BooleanFalse = 2,
    Byte = 3,
    I16 = 4,
    I32 = 5,
    I64 = 6,
    Double = 7,
    Binary = 8,
    List = 9,
    Set = 10,
    Map = 11,
    Struct = 12,
    Uuid = 13
}

internal readonly record struct CompactThriftField(short Id, CompactThriftType Type);

internal sealed class CompactThriftReader(byte[] buffer)
{
    private const int MaximumNestingDepth = 32;
    private readonly byte[] _buffer = buffer;
    private int _position;

    public CompactThriftField? ReadFieldHeader(short lastFieldId)
    {
        var header = ReadByte();
        if (header == 0)
        {
            return null;
        }

        var fieldType = (CompactThriftType)(header & 0x0F);
        var delta = (header >> 4) & 0x0F;
        var fieldId = delta != 0 ? (short)(lastFieldId + delta) : ReadZigZagInt16();
        return new CompactThriftField(fieldId, fieldType);
    }

    public (CompactThriftType ElementType, int Count) ReadListHeader()
    {
        var header = ReadByte();
        var elementType = (CompactThriftType)(header & 0x0F);
        var size = (header >> 4) & 0x0F;
        var count = size == 15 ? ReadLengthInt32() : size;
        return (elementType, count);
    }

    public string ReadString(int maxBytes)
    {
        var length = ReadLengthInt32();
        if (length < 0 || length > maxBytes || length > _buffer.Length - _position)
        {
            throw new InvalidDataException("Parquet Thrift string length is invalid or exceeds the supported budget.");
        }

        var text = Encoding.UTF8.GetString(_buffer, _position, length);
        _position += length;
        return text;
    }

    public int ReadZigZagInt32()
    {
        var encoded = ReadVarUInt32();
        return (int)((encoded >> 1) ^ (uint)-(int)(encoded & 1));
    }

    public short ReadZigZagInt16()
    {
        var value = ReadZigZagInt32();
        if (value is < short.MinValue or > short.MaxValue)
        {
            throw new InvalidDataException("Parquet Thrift int16 field exceeds 16-bit signed integer range.");
        }

        return (short)value;
    }

    public void SkipValue(CompactThriftType type, int depth)
    {
        if (depth > MaximumNestingDepth)
        {
            throw new InvalidDataException("Parquet Thrift metadata exceeds the supported nesting depth.");
        }

        if (TrySkipScalar(type))
        {
            return;
        }

        SkipComposite(type, depth + 1);
    }

    private bool TrySkipScalar(CompactThriftType type)
    {
        switch (type)
        {
            case CompactThriftType.BooleanTrue:
            case CompactThriftType.BooleanFalse:
                return true;
            case CompactThriftType.Byte:
                SkipBytes(1);
                return true;
            case CompactThriftType.I16:
            case CompactThriftType.I32:
                _ = ReadVarUInt32();
                return true;
            case CompactThriftType.I64:
                _ = ReadVarUInt64();
                return true;
            case CompactThriftType.Double:
                SkipBytes(8);
                return true;
            case CompactThriftType.Binary:
                SkipBytes(ReadLengthInt32());
                return true;
            case CompactThriftType.Uuid:
                SkipBytes(16);
                return true;
            default:
                return false;
        }
    }

    private void SkipComposite(CompactThriftType type, int nextDepth)
    {
        switch (type)
        {
            case CompactThriftType.List:
            case CompactThriftType.Set:
                SkipCollection(nextDepth);
                return;
            case CompactThriftType.Map:
                SkipMap(nextDepth);
                return;
            case CompactThriftType.Struct:
                SkipStruct(nextDepth);
                return;
            default:
                throw new InvalidDataException($"Unsupported Parquet Thrift type code '{(byte)type}'.");
        }
    }

    private void SkipCollection(int depth)
    {
        var (elementType, count) = ReadListHeader();
        for (var i = 0; i < count; i++)
        {
            SkipCollectionElement(elementType, depth);
        }
    }

    private void SkipMap(int depth)
    {
        var count = ReadLengthInt32();
        if (count == 0)
        {
            return;
        }

        var kvTypes = ReadByte();
        var keyType = (CompactThriftType)((kvTypes >> 4) & 0x0F);
        var valueType = (CompactThriftType)(kvTypes & 0x0F);
        for (var i = 0; i < count; i++)
        {
            SkipCollectionElement(keyType, depth);
            SkipCollectionElement(valueType, depth);
        }
    }

    // In Thrift Compact Protocol collections (lists/sets/maps), booleans occupy 1 byte.
    private void SkipCollectionElement(CompactThriftType type, int depth)
    {
        if (type is CompactThriftType.BooleanTrue or CompactThriftType.BooleanFalse)
        {
            SkipBytes(1);
            return;
        }

        SkipValue(type, depth);
    }

    private void SkipStruct(int depth)
    {
        short lastFieldId = 0;
        while (ReadFieldHeader(lastFieldId) is { } field)
        {
            lastFieldId = field.Id;
            SkipValue(field.Type, depth);
        }
    }

    private byte ReadByte()
    {
        if (_position >= _buffer.Length)
        {
            throw new InvalidDataException("Unexpected end of Parquet Thrift metadata.");
        }

        return _buffer[_position++];
    }

    private int ReadLengthInt32()
    {
        var value = ReadVarUInt32();
        if (value > int.MaxValue)
        {
            throw new InvalidDataException("Parquet Thrift metadata length exceeds 32-bit signed integer range.");
        }

        return (int)value;
    }

    private void SkipBytes(int count)
    {
        if (count < 0 || count > _buffer.Length - _position)
        {
            throw new InvalidDataException("Parquet Thrift metadata byte length exceeds buffer bounds.");
        }

        _position += count;
    }

    private uint ReadVarUInt32()
    {
        uint result = 0;
        var shift = 0;
        while (shift < 35)
        {
            var current = ReadByte();
            result |= (uint)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }

        throw new InvalidDataException("Malformed Parquet Thrift varint32.");
    }

    private ulong ReadVarUInt64()
    {
        ulong result = 0;
        var shift = 0;
        while (shift < 70)
        {
            var current = ReadByte();
            result |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }

        throw new InvalidDataException("Malformed Parquet Thrift varint64.");
    }
}
