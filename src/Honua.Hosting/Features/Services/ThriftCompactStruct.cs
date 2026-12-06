// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Services;

// A Thrift compact-protocol struct read into an editable field tree and written back unchanged
// apart from the fields a caller sets. Parquet footers are Thrift compact structs.
internal sealed class ThriftCompactStruct
{
    private const byte Stop = 0;
    private const byte BooleanTrue = 1;
    private const byte BooleanFalse = 2;
    private const byte ByteType = 3;
    private const byte I16 = 4;
    private const byte I32 = 5;
    private const byte I64 = 6;
    private const byte DoubleType = 7;
    private const byte Binary = 8;
    private const byte ListType = 9;
    private const byte SetType = 10;
    private const byte MapType = 11;
    private const byte StructType = 12;
    private const int MaxDepth = 64;

    private readonly List<Field> _fields = [];

    public static ThriftCompactStruct Read(ReadOnlySpan<byte> payload)
    {
        var position = 0;
        return ReadStruct(payload, ref position, depth: 0);
    }

    public byte[] ToArray()
    {
        var output = new List<byte>();
        WriteStruct(output, this);
        return [.. output];
    }

    public ThriftCompactStruct StructField(short id)
        => Value(id) as ThriftCompactStruct ?? throw new InvalidDataException($"Thrift field {id} is not a struct.");

    public IReadOnlyList<object> ListField(short id)
        => (Value(id) as ThriftList ?? throw new InvalidDataException($"Thrift field {id} is not a list.")).Items;

    public void SetI32(short id, int value) => Set(id, I32, (long)value);

    public void SetI64(short id, long value) => Set(id, I64, value);

    public void SetStruct(short id, ThriftCompactStruct value) => Set(id, StructType, value);

    private object Value(short id)
        => _fields.Find(field => field.Id == id)?.Value ?? throw new InvalidDataException($"Thrift field {id} is missing.");

    private void Set(short id, byte type, object value)
    {
        var existing = _fields.Find(field => field.Id == id);
        if (existing is null)
        {
            _fields.Add(new Field(id, type, value));
        }
        else
        {
            existing.Type = type;
            existing.Value = value;
        }
    }

    private static ThriftCompactStruct ReadStruct(ReadOnlySpan<byte> payload, ref int position, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidDataException("Thrift struct nesting is too deep.");
        }

        var result = new ThriftCompactStruct();
        short lastId = 0;
        while (true)
        {
            var header = ReadByte(payload, ref position);
            if (header == Stop)
            {
                return result;
            }

            var type = (byte)(header & 0x0F);
            var delta = header >> 4;
            var id = delta == 0 ? checked((short)ReadZigZag(payload, ref position)) : checked((short)(lastId + delta));
            lastId = id;
            result._fields.Add(new Field(id, type, ReadValue(payload, ref position, type, depth)));
        }
    }

    private static object ReadValue(ReadOnlySpan<byte> payload, ref int position, byte type, int depth)
    {
        switch (type)
        {
            case BooleanTrue:
                return true;
            case BooleanFalse:
                return false;
            case ByteType:
                return ReadByte(payload, ref position);
            case I16 or I32 or I64:
                return ReadZigZag(payload, ref position);
            case DoubleType:
                return ReadBytes(payload, ref position, sizeof(double));
            case Binary:
                return ReadBytes(payload, ref position, checked((int)ReadVarint(payload, ref position)));
            case ListType or SetType:
                var header = ReadByte(payload, ref position);
                var count = header >> 4 == 0x0F ? checked((int)ReadVarint(payload, ref position)) : header >> 4;
                var elementType = (byte)(header & 0x0F);
                var items = new List<object>(Math.Min(count, payload.Length - position));
                for (var i = 0; i < count; i++)
                {
                    items.Add(ReadValue(payload, ref position, ListElementType(elementType), depth + 1));
                }

                return new ThriftList(elementType, items);
            case StructType:
                return ReadStruct(payload, ref position, depth + 1);
            default:
                throw new InvalidDataException($"Thrift compact type {type} is not supported in a Parquet footer.");
        }
    }

    // Booleans inside a list are one byte each rather than folded into a field header.
    private static byte ListElementType(byte elementType) => elementType is BooleanTrue or BooleanFalse ? ByteType : elementType;

    private static void WriteStruct(List<byte> output, ThriftCompactStruct value)
    {
        short lastId = 0;
        foreach (var field in value._fields.OrderBy(field => field.Id))
        {
            var type = field.Type is BooleanTrue or BooleanFalse ? ((bool)field.Value ? BooleanTrue : BooleanFalse) : field.Type;
            var delta = field.Id - lastId;
            if (delta is > 0 and <= 15)
            {
                output.Add((byte)((delta << 4) | type));
            }
            else
            {
                output.Add(type);
                WriteZigZag(output, field.Id);
            }

            lastId = field.Id;
            WriteValue(output, type, field.Value);
        }

        output.Add(Stop);
    }

    private static void WriteValue(List<byte> output, byte type, object value)
    {
        switch (type)
        {
            case BooleanTrue or BooleanFalse:
                return;
            case ByteType:
                output.Add((byte)value);
                return;
            case I16 or I32 or I64:
                WriteZigZag(output, (long)value);
                return;
            case DoubleType:
                output.AddRange((byte[])value);
                return;
            case Binary:
                var bytes = (byte[])value;
                WriteVarint(output, (ulong)bytes.Length);
                output.AddRange(bytes);
                return;
            case ListType or SetType:
                var list = (ThriftList)value;
                if (list.Items.Count < 15)
                {
                    output.Add((byte)((list.Items.Count << 4) | list.ElementType));
                }
                else
                {
                    output.Add((byte)(0xF0 | list.ElementType));
                    WriteVarint(output, (ulong)list.Items.Count);
                }

                foreach (var item in list.Items)
                {
                    WriteValue(output, ListElementType(list.ElementType), item);
                }

                return;
            case StructType:
                WriteStruct(output, (ThriftCompactStruct)value);
                return;
            default:
                throw new InvalidDataException($"Thrift compact type {type} is not supported in a Parquet footer.");
        }
    }

    private static byte ReadByte(ReadOnlySpan<byte> payload, ref int position)
    {
        if (position >= payload.Length)
        {
            throw new InvalidDataException("Thrift struct ends early.");
        }

        return payload[position++];
    }

    private static byte[] ReadBytes(ReadOnlySpan<byte> payload, ref int position, int length)
    {
        if (length < 0 || length > payload.Length - position)
        {
            throw new InvalidDataException("Thrift struct ends early.");
        }

        var bytes = payload.Slice(position, length).ToArray();
        position += length;
        return bytes;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> payload, ref int position)
    {
        ulong result = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var next = ReadByte(payload, ref position);
            result |= (ulong)(next & 0x7F) << shift;
            if (next < 0x80)
            {
                return result;
            }
        }

        throw new InvalidDataException("Thrift varint is too long.");
    }

    private static long ReadZigZag(ReadOnlySpan<byte> payload, ref int position)
    {
        var raw = ReadVarint(payload, ref position);
        return (long)(raw >> 1) ^ -(long)(raw & 1);
    }

    private static void WriteVarint(List<byte> output, ulong value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }

        output.Add((byte)value);
    }

    private static void WriteZigZag(List<byte> output, long value) => WriteVarint(output, (ulong)((value << 1) ^ (value >> 63)));

    internal static ThriftCompactStruct EmptyUnion(short member)
    {
        var union = new ThriftCompactStruct();
        union.SetStruct(member, new ThriftCompactStruct());
        return union;
    }

    private sealed class Field(short id, byte type, object value)
    {
        public short Id { get; } = id;

        public byte Type { get; set; } = type;

        public object Value { get; set; } = value;
    }

    private sealed record ThriftList(byte ElementType, List<object> Items);
}
