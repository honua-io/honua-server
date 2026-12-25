// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using Google.Protobuf;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

// Messages written field by field, so a test can hold millions of entries without creating their objects.
internal static class GrpcWireMessages
{
    public static byte[] Entry(int field, byte[] content)
        => Write(output =>
        {
            output.WriteTag(field, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(UnsafeByteOperations.UnsafeWrap(content));
        });

    public static byte[] Repeat(byte[] content, int count)
    {
        var message = new byte[content.Length * count];
        for (var index = 0; index < count; index++)
        {
            content.CopyTo(message, index * content.Length);
        }

        return message;
    }

    public static byte[] EmptyEntries(int field, int count) => Repeat(Entry(field, []), count);

    // An elevation profile request whose line has this many empty paths.
    public static byte[] ElevationLine(int pathCount) => Entry(3, EmptyEntries(field: 1, pathCount));

    public static ReadOnlySequence<byte> Split(byte[] message, int segmentLength)
    {
        var first = new Segment(message.AsMemory(0, Math.Min(segmentLength, message.Length)), previous: null);
        var last = first;
        for (var start = segmentLength; start < message.Length; start += segmentLength)
        {
            last = new Segment(message.AsMemory(start, Math.Min(segmentLength, message.Length - start)), last);
        }

        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, Segment? previous)
        {
            Memory = memory;
            if (previous is not null)
            {
                RunningIndex = previous.RunningIndex + previous.Memory.Length;
                previous.Next = this;
            }
        }
    }

    public static byte[] Write(Action<CodedOutputStream> write)
    {
        using var stream = new MemoryStream();
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            write(output);
        }

        return stream.ToArray();
    }
}
