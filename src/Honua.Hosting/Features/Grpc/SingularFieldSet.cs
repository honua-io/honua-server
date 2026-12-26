// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Google.Protobuf.Reflection;

namespace Honua.Infrastructure.Grpc;

// The singular message fields and oneofs one message has set. The parser merges a repeated one into the first,
// so a message that sets one twice is refused.
internal struct SingularFieldSet
{
    // The fields a request message can have before two of them share a bit.
    internal const int MaxFields = 128;

    private UInt128 _set;

    public void Add(FieldDescriptor? field)
    {
        if (field is null || field.IsRepeated)
        {
            return;
        }

        var choice = field.RealContainingOneof;
        if (choice is null && field.FieldType != FieldType.Message)
        {
            return;
        }

        var bit = UInt128.One << (choice?.Fields[0] ?? field).Index;
        if ((_set & bit) != 0)
        {
            throw GrpcMessageScanner.Refusal($"Field '{choice?.Name ?? field.Name}' is set more than once in a message.");
        }

        _set |= bit;
    }
}
