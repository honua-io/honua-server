// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using Google.Protobuf.Reflection;

namespace Honua.Infrastructure.Grpc;

internal readonly record struct PackedField(FieldDescriptor Field, ReadOnlySequence<byte> Payload)
{
    // The last byte of every variable-length integer has its high bit clear.
    public int CountVarints()
    {
        var count = 0;
        foreach (var segment in Payload)
        {
            foreach (var value in segment.Span)
            {
                count += value < ContinuationBit ? 1 : 0;
            }
        }

        return count;
    }

    private const byte ContinuationBit = 0x80;
}
