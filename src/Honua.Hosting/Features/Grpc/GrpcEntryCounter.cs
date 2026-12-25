// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Google.Protobuf.Reflection;

namespace Honua.Infrastructure.Grpc;

// Counts what the generated parser would turn into objects, and refuses the message once a limit is passed.
internal class GrpcEntryCounter(GrpcMessageLimits limits)
{
    private long _entries;

    // An entry the message type does not define has no field; the parser keeps it as an unknown field.
    public virtual void CountEntry(FieldDescriptor? field)
    {
        if (++_entries > limits.MaxEntries)
        {
            var limit = limits.MaxEntries.ToString(CultureInfo.InvariantCulture);
            throw GrpcMessageScanner.Refusal($"Too many entries in a single message. Maximum per message: {limit}.");
        }
    }

    // Packed numbers are stored as plain values, so the size of the message already bounds them.
    public virtual void CountPackedValues(PackedField packed)
    {
    }
}
