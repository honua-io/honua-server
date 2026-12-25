// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

// Writes messages that mostly follow their type, with random fields and wire types mixed in.
internal sealed class RandomGrpcMessageWriter(int seed)
{
    private const int MaxDepth = 6;
    private const int WireTypeCount = 8;
    private const uint StartGroup = 3;
    private const uint EndGroup = 4;

    private readonly Random _random = new(seed);

    public byte[] Write(MessageDescriptor type) => Fields(type, depth: 0);

    private byte[] Fields(MessageDescriptor? type, int depth)
        => GrpcWireMessages.Write(output =>
        {
            for (var remaining = _random.Next(1, 5); remaining > 0; remaining--)
            {
                WriteField(output, type, depth);
            }
        });

    private void WriteField(CodedOutputStream output, MessageDescriptor? type, int depth)
    {
        var fields = type?.Fields.InDeclarationOrder() ?? [];
        var field = fields.Count > 0 && _random.Next(20) > 0 ? fields[_random.Next(fields.Count)] : null;
        var number = (uint)(field?.FieldNumber ?? _random.Next(1, 2_000));
        var wireType = field is null || _random.Next(20) == 0 ? (uint)_random.Next(WireTypeCount) : WireTypeOf(field);

        output.WriteUInt32((number << 3) | wireType);
        switch (wireType)
        {
            case 0:
                output.WriteUInt64((ulong)_random.NextInt64());
                break;
            case 1:
                output.WriteFixed64((ulong)_random.NextInt64());
                break;
            case 2:
                output.WriteBytes(ByteString.CopyFrom(Content(field, depth)));
                break;
            case StartGroup when depth < MaxDepth:
                foreach (var value in Fields(type, depth + 1))
                {
                    output.WriteRawTag(value);
                }

                output.WriteUInt32((number << 3) | EndGroup);
                break;
            case 5:
                output.WriteFixed32((uint)_random.Next());
                break;
        }
    }

    private byte[] Content(FieldDescriptor? field, int depth)
    {
        if (depth >= MaxDepth)
        {
            return [];
        }

        return field?.FieldType switch
        {
            FieldType.Message => Fields(field.MessageType, depth + 1),
            FieldType.String => "text"u8.ToArray(),
            _ => new byte[8 * _random.Next(3)],
        };
    }

    private static uint WireTypeOf(FieldDescriptor field)
        => field.FieldType switch
        {
            FieldType.Message or FieldType.String or FieldType.Bytes => 2,
            FieldType.Double or FieldType.Fixed64 or FieldType.SFixed64 => 1,
            FieldType.Float or FieldType.Fixed32 or FieldType.SFixed32 => 5,
            _ => 0,
        };
}
