// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;

namespace Honua.Core.Features.FileImport.Services;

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
    private const int MaxInitialListCapacity = 4096;
    internal const int MaxPayloadBytes = ParquetFooter.MaxFooterBytes;
    internal const int MaxElementCount = 500_000;

    private readonly List<Field> _fields = [];

    public static ThriftCompactStruct Read(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new InvalidDataException(
                $"Thrift metadata size ({payload.Length:N0} bytes) exceeds the maximum allowed size of {MaxPayloadBytes:N0} bytes.");
        }

        var reader = new CompactReader(payload);
        return reader.ReadStruct(depth: 0);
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

    public IReadOnlyList<ThriftCompactStruct> StructListField(short id)
        => [.. ListField(id).Select(item => item as ThriftCompactStruct
            ?? throw new InvalidDataException($"Thrift field {id} is not a list of structs."))];

    public string? StringField(short id)
        => _fields.Find(field => field.Id == id) is { Type: Binary, Value: byte[] bytes } ? Encoding.UTF8.GetString(bytes) : null;

    public void SetI32(short id, int value) => Set(id, I32, (long)value);

    public void SetDouble(short id, double value)
    {
        var bytes = new byte[sizeof(double)];
        BinaryPrimitives.WriteDoubleLittleEndian(bytes, value);
        Set(id, DoubleType, bytes);
    }

    public double? DoubleField(short id)
        => _fields.Find(field => field.Id == id) is { Type: DoubleType, Value: byte[] bytes }
            ? BinaryPrimitives.ReadDoubleLittleEndian(bytes)
            : null;

    public void SetString(short id, string value) => Set(id, Binary, Encoding.UTF8.GetBytes(value));

    public void SetI32List(short id, IEnumerable<int> values)
        => Set(id, ListType, new ThriftList(I32, [.. values.Select(static value => (object)(long)value)]));

    public void Remove(short id) => _fields.RemoveAll(field => field.Id == id);

    public bool Has(short id) => _fields.Exists(field => field.Id == id);

    public long? IntegerField(short id)
        => _fields.Find(field => field.Id == id) is { Type: I16 or I32 or I64, Value: long value } ? value : null;

    public void SetI64(short id, long value) => Set(id, I64, value);

    public void SetStruct(short id, ThriftCompactStruct value) => Set(id, StructType, value);

    internal static ThriftCompactStruct EmptyUnion(short member)
    {
        var union = new ThriftCompactStruct();
        union.SetStruct(member, new ThriftCompactStruct());
        return union;
    }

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
                WriteList(output, (ThriftList)value);
                return;
            case StructType:
                WriteStruct(output, (ThriftCompactStruct)value);
                return;
            default:
                throw new InvalidDataException($"Thrift compact type {type} is not supported in a Parquet footer.");
        }
    }

    private static void WriteList(List<byte> output, ThriftList list)
    {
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

    private ref struct CompactReader(ReadOnlySpan<byte> payload)
    {
        private readonly ReadOnlySpan<byte> _payload = payload;
        private int _position;
        private int _elementCount;

        public ThriftCompactStruct ReadStruct(int depth)
        {
            RequireDepth(depth);

            var result = new ThriftCompactStruct();
            short lastId = 0;
            while (true)
            {
                var header = ReadByte();
                if (header == Stop)
                {
                    return result;
                }

                ConsumeElement();
                var type = (byte)(header & 0x0F);
                var delta = header >> 4;
                var id = ResolveFieldId(delta, lastId);
                lastId = id;
                result._fields.Add(new Field(id, type, ReadValue(type, depth)));
            }
        }

        private short ResolveFieldId(int delta, short lastId)
        {
            var rawId = delta == 0 ? ReadZigZag() : (long)lastId + delta;
            if (rawId is < short.MinValue or > short.MaxValue)
            {
                throw new InvalidDataException("Thrift field identifier is out of range.");
            }

            return (short)rawId;
        }

        private object ReadValue(byte type, int depth) => type switch
        {
            BooleanTrue => true,
            BooleanFalse => false,
            ByteType => ReadByte(),
            I16 or I32 or I64 => ReadZigZag(),
            DoubleType => ReadBytes(sizeof(double)),
            Binary => ReadBinary(),
            ListType or SetType => ReadList(depth),
            StructType => ReadStruct(depth + 1),
            _ => throw new InvalidDataException($"Thrift compact type {type} is not supported in a Parquet footer.")
        };

        private byte[] ReadBinary()
        {
            var rawLength = ReadVarint();
            if (rawLength > (ulong)(_payload.Length - _position))
            {
                throw new InvalidDataException("Thrift struct ends early.");
            }

            return ReadBytes((int)rawLength);
        }

        private ThriftList ReadList(int depth)
        {
            RequireDepth(depth);
            var header = ReadByte();
            var rawCount = header >> 4 == 0x0F ? ReadVarint() : (ulong)(header >> 4);
            var remainingElements = (ulong)(MaxElementCount - _elementCount);
            if (rawCount > remainingElements)
            {
                throw new InvalidDataException(
                    $"Thrift metadata exceeds the maximum allowed element count of {MaxElementCount:N0}.");
            }

            if (rawCount > (ulong)(_payload.Length - _position))
            {
                throw new InvalidDataException("Thrift struct ends early.");
            }

            var count = (int)rawCount;
            var elementType = (byte)(header & 0x0F);
            var items = new List<object>(Math.Min(count, MaxInitialListCapacity));
            for (var i = 0; i < count; i++)
            {
                ConsumeElement();
                items.Add(ReadValue(ListElementType(elementType), depth + 1));
            }

            return new ThriftList(elementType, items);
        }

        private void ConsumeElement()
        {
            if (++_elementCount > MaxElementCount)
            {
                throw new InvalidDataException(
                    $"Thrift metadata exceeds the maximum allowed element count of {MaxElementCount:N0}.");
            }
        }

        private static void RequireDepth(int depth)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("Thrift struct nesting is too deep.");
            }
        }

        private byte ReadByte()
        {
            if (_position >= _payload.Length)
            {
                throw new InvalidDataException("Thrift struct ends early.");
            }

            return _payload[_position++];
        }

        private byte[] ReadBytes(int length)
        {
            if (length < 0 || length > _payload.Length - _position)
            {
                throw new InvalidDataException("Thrift struct ends early.");
            }

            var bytes = _payload.Slice(_position, length).ToArray();
            _position += length;
            return bytes;
        }

        private ulong ReadVarint()
        {
            ulong result = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                var next = ReadByte();
                result |= (ulong)(next & 0x7F) << shift;
                if (next < 0x80)
                {
                    return result;
                }
            }

            throw new InvalidDataException("Thrift varint is too long.");
        }

        private long ReadZigZag()
        {
            var raw = ReadVarint();
            return (long)(raw >> 1) ^ -(long)(raw & 1);
        }
    }

    private sealed class Field(short id, byte type, object value)
    {
        public short Id { get; } = id;

        public byte Type { get; set; } = type;

        public object Value { get; set; } = value;
    }

    private sealed record ThriftList(byte ElementType, List<object> Items);
}
