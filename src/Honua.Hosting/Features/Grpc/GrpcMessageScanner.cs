// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;

namespace Honua.Infrastructure.Grpc;

// Walks the wire format of a message without creating its objects. The generated parser skips some malformed bytes
// that end the walk, so a message that cannot be walked to its end is refused and never reaches the parser.
internal ref struct GrpcMessageScanner
{
    // Above the parser's own depth limit, so every message the parser accepts can be walked.
    private const int MaxDepth = 256;
    private const int MaxVarintBytes = 10;
    private const int WireTypeBits = 3;

    private readonly GrpcEntryCounter _counter;
    private SequenceReader<byte> _reader;

    private GrpcMessageScanner(ReadOnlySequence<byte> message, GrpcEntryCounter counter)
    {
        _reader = new SequenceReader<byte>(message);
        _counter = counter;
    }

    private readonly record struct Scope(MessageDescriptor Type, long End, int Depth);

    public static void Scan(ReadOnlySequence<byte> message, MessageDescriptor type, GrpcEntryCounter counter)
    {
        var scanner = new GrpcMessageScanner(message, counter);
        if (!scanner.TryScanFields(new Scope(type, message.Length, Depth: 0)))
        {
            throw Refusal("The message is malformed.");
        }
    }

    internal static RpcException Refusal(string detail) => new(new Status(StatusCode.InvalidArgument, detail));

    private bool TryScanFields(Scope scope)
    {
        var openGroups = 0;
        var singularFields = new SingularFieldSet();
        while (_reader.Consumed < scope.End)
        {
            if (ReadVarint() is not { } tag || (uint)tag >> WireTypeBits == 0)
            {
                return false;
            }

            var wireType = WireFormat.GetTagWireType((uint)tag);
            openGroups += GroupChange(wireType);
            // Fields inside a group belong to no known type.
            var field = openGroups == 0 ? FindField(scope.Type, (uint)tag) : null;
            singularFields.Add(field);
            if (openGroups < 0 || !TryScanValue(field, wireType, scope))
            {
                return false;
            }
        }

        return openGroups == 0 && _reader.Consumed == scope.End;
    }

    // The parser keeps a known field with an unexpected wire type as an unknown field.
    private static FieldDescriptor? FindField(MessageDescriptor type, uint tag)
    {
        var wireType = WireFormat.GetTagWireType(tag);
        return type.FindFieldByNumber(WireFormat.GetTagFieldNumber(tag)) is { } field
               && (wireType == ElementWireType(field)
                   || (field.IsRepeated && wireType == WireFormat.WireType.LengthDelimited))
            ? field
            : null;
    }

    private static WireFormat.WireType ElementWireType(FieldDescriptor field)
        => field.FieldType switch
        {
            FieldType.Message or FieldType.String or FieldType.Bytes => WireFormat.WireType.LengthDelimited,
            FieldType.Double or FieldType.Fixed64 or FieldType.SFixed64 => WireFormat.WireType.Fixed64,
            FieldType.Float or FieldType.Fixed32 or FieldType.SFixed32 => WireFormat.WireType.Fixed32,
            _ => WireFormat.WireType.Varint,
        };

    private static int GroupChange(WireFormat.WireType wireType)
        => wireType switch
        {
            WireFormat.WireType.StartGroup => 1,
            WireFormat.WireType.EndGroup => -1,
            _ => 0,
        };

    private bool TryScanValue(FieldDescriptor? field, WireFormat.WireType wireType, Scope scope)
    {
        if (wireType == WireFormat.WireType.LengthDelimited)
        {
            return TryScanDelimited(field, scope);
        }

        if (wireType != WireFormat.WireType.EndGroup && (field is null || field.IsRepeated))
        {
            _counter.CountEntry(field);
        }

        return wireType switch
        {
            WireFormat.WireType.Varint => ReadVarint() is not null,
            WireFormat.WireType.Fixed64 => TrySkip(sizeof(ulong)),
            WireFormat.WireType.Fixed32 => TrySkip(sizeof(uint)),
            WireFormat.WireType.StartGroup or WireFormat.WireType.EndGroup => true,
            _ => false,
        };
    }

    private bool TryScanDelimited(FieldDescriptor? field, Scope scope)
    {
        if (ReadVarint() is not { } declared || (int)declared < 0 || _reader.Consumed + (int)declared > scope.End)
        {
            return false;
        }

        var length = (int)declared;
        if (field is { IsRepeated: true } && ElementWireType(field) != WireFormat.WireType.LengthDelimited)
        {
            _counter.CountPackedValues(new PackedField(field, _reader.UnreadSequence.Slice(0, length)));
            return TrySkip(length);
        }

        if (field is null || field.IsRepeated)
        {
            _counter.CountEntry(field);
        }

        return field?.FieldType == FieldType.Message
            ? scope.Depth < MaxDepth
              && TryScanFields(new Scope(field.MessageType, _reader.Consumed + length, scope.Depth + 1))
            : TrySkip(length);
    }

    private bool TrySkip(int length)
    {
        if (_reader.Remaining < length)
        {
            return false;
        }

        _reader.Advance(length);
        return true;
    }

    // Null when the message ends first or the number is longer than any valid one.
    private ulong? ReadVarint()
    {
        var value = 0UL;
        for (var index = 0; index < MaxVarintBytes; index++)
        {
            if (!_reader.TryRead(out var next))
            {
                return null;
            }

            value |= (ulong)(next & 0x7F) << (7 * index);
            if (next < 0x80)
            {
                return value;
            }
        }

        return null;
    }
}
