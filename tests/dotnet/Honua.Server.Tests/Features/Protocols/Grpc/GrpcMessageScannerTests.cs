// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections;
using FluentAssertions;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Infrastructure.Grpc;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class GrpcMessageScannerTests
{
    private static readonly MessageDescriptor[] _requests =
        [.. new[]
            {
                Proto.FeatureService.Descriptor,
                Proto.ProcessService.Descriptor,
                Proto.ElevationService.Descriptor,
                Proto.SceneService.Descriptor,
                Proto.TileService.Descriptor,
                Proto.SpecService.Descriptor,
            }
            .SelectMany(static service => service.Methods).Select(static method => method.InputType)];

    [UnitTest]
    public void Scan_RandomMessages_CountsAtLeastTheEntriesTheParserCreates()
    {
        const int messageCount = 60_000;
        var writer = new RandomGrpcMessageWriter(seed: 20_261);
        var parsed = 0;

        for (var index = 0; index < messageCount; index++)
        {
            var type = _requests[index % _requests.Length];
            var message = writer.Write(type);
            if (CountedEntries(message, type) is not { } counted || Parse(message, type) is not { } request)
            {
                continue;
            }

            parsed++;
            CreatedEntries(request).Should().BeLessThanOrEqualTo(
                counted, "the scanner reads {0} {1} as the parser does", type.Name, Convert.ToHexString(message));
        }

        parsed.Should().BeGreaterThan(messageCount / 10);
    }

    [UnitTest]
    public void EveryRequestMessage_HasFewerFieldsThanTheSetHolds()
    {
        var seen = new HashSet<MessageDescriptor>();
        var pending = new Stack<MessageDescriptor>(_requests);
        while (pending.TryPop(out var type))
        {
            if (seen.Add(type))
            {
                type.Fields.InDeclarationOrder().Count.Should().BeLessThanOrEqualTo(SingularFieldSet.MaxFields, type.FullName);
                foreach (var field in type.Fields.InDeclarationOrder().Where(static field => field.FieldType == FieldType.Message))
                {
                    pending.Push(field.MessageType);
                }
            }
        }
    }

    private sealed class RecordingCounter()
        : GrpcEntryCounter(new GrpcMessageLimits(new EditLimits(), MaxMessageBytes: int.MaxValue))
    {
        public int Entries { get; private set; }

        public override void CountEntry(FieldDescriptor? field) => Entries++;
    }

    // Null when the message is refused, so that the parser does not get it.
    private static int? CountedEntries(byte[] message, MessageDescriptor type)
    {
        var counter = new RecordingCounter();
        try
        {
            GrpcMessageScanner.Scan(new ReadOnlySequence<byte>(message), type, counter);
            return counter.Entries;
        }
        catch (RpcException)
        {
            return null;
        }
    }

    private static IMessage? Parse(byte[] message, MessageDescriptor type)
    {
        try
        {
            return type.Parser.ParseFrom(message);
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    private static int CreatedEntries(IMessage message)
        => message.Descriptor.Fields.InDeclarationOrder().Sum(field => FieldEntries(field, field.Accessor.GetValue(message)));

    private static int FieldEntries(FieldDescriptor field, object? value)
        => value switch
        {
            IDictionary map => map.Count + map.Values.OfType<IMessage>().Sum(static child => CreatedEntries(child)),
            IList list when field.FieldType is FieldType.Message or FieldType.String or FieldType.Bytes
                => list.Count + list.OfType<IMessage>().Sum(static child => CreatedEntries(child)),
            IMessage child => CreatedEntries(child),
            _ => 0,
        };
}
