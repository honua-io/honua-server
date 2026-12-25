// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using FluentAssertions.Execution;
using Google.Protobuf;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Protocol(TestProtocols.Grpc)]
[Operation(Operations.ApplyEdits)]
public sealed class GrpcMessageEntryLimitTests
{
    private const string ApplyEdits = "ApplyEdits";
    private const string ApplyServiceEdits = "ApplyServiceEdits";
    private const string SubmitJob = "SubmitJob";
    private const string TooManyFeatures = "Too many features in a single edit operation. Maximum per operation: 500.";
    private const string TooManyEntries = "Too many entries in a single message. Maximum per message: 1048576.";
    private const string TooManyEntriesWithoutIdentity = "Too many entries in a single message. Maximum per message: 65536.";
    private const int Adds = 3;
    private const int Updates = 4;
    private const int Deletes = 5;
    private const int DeleteGlobalIds = 10;
    private const int Attributes = 2;
    private const int Geometry = 3;
    private const int AttributeValues = 5;
    private const int UndefinedField = 900;

    private const int Plan = 1;
    private const int Steps = 4;
    private const string Malformed = "The message is malformed.";

    // Field 3 with a wire type that does not exist.
    private static readonly byte[] _unreadableTag = [0x1E];

    private static readonly string _geometryKind = Proto.Geometry.Descriptor.FindFieldByNumber(3).RealContainingOneof.Name;

    // A refused message is counted without creating its entries.
    private const long RefusalAllocationLimit = 1024 * 1024;

    // Fits the anonymous message ceiling of 1 MB at two bytes per entry.
    private const int AnonymousEntryCount = 500_000;
    private const int EntryCount = 1_100_000;

    [UnitTheory]
    [InlineData(Adds)]
    [InlineData(Updates)]
    [InlineData(DeleteGlobalIds)]
    public void ApplyEdits_BeyondTheFeatureLimit_IsRefused(int field)
    {
        var message = GrpcWireMessages.EmptyEntries(field, AnonymousEntryCount);

        ShouldRefuse<Proto.ApplyEditsRequest>(RegisteredRequestParser.SignedIn(), new RefusedMessage(ApplyEdits, message, TooManyFeatures));
        ShouldRefuse<Proto.ApplyEditsRequest>(RegisteredRequestParser.Anonymous(), new RefusedMessage(ApplyEdits, message, TooManyFeatures));
    }

    [UnitTest]
    public void ApplyEdits_PackedDeletesBeyondTheFeatureLimit_IsRefused()
    {
        var packed = GrpcWireMessages.Entry(Deletes, GrpcWireMessages.Repeat([0x81, 0x01], EntryCount));

        ShouldRefuse<Proto.ApplyEditsRequest>(RegisteredRequestParser.SignedIn(), new RefusedMessage(ApplyEdits, packed, TooManyFeatures));
    }

    [UnitTest]
    public void ApplyEdits_DeletesWrittenOneByOneBeyondTheFeatureLimit_IsRefused()
    {
        var single = GrpcWireMessages.Write(output =>
        {
            output.WriteTag(Deletes, WireFormat.WireType.Varint);
            output.WriteInt64(7);
        });

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.SignedIn(), new RefusedMessage(ApplyEdits, GrpcWireMessages.Repeat(single, 501), TooManyFeatures));
    }

    [UnitTest]
    public void ApplyEdits_BeyondTheConfiguredRequestTotal_IsRefused()
    {
        var parser = RegisteredRequestParser.SignedIn(new EditLimits { MaxFeaturesPerEdit = 3, MaxEditsPerTransaction = 5 });
        byte[] message = [.. GrpcWireMessages.EmptyEntries(Adds, 3), .. GrpcWireMessages.EmptyEntries(Updates, 3)];

        Refusal(() => parser.Parse<Proto.ApplyEditsRequest>(ApplyEdits, message))
            .Should().Be("Too many edits in a single request. Maximum per request: 5.");
    }

    [UnitTest]
    public void ApplyServiceEdits_BeyondTheFeatureLimitAcrossLayers_IsRefused()
    {
        var layer = GrpcWireMessages.Entry(2, GrpcWireMessages.EmptyEntries(field: 2, count: 251));

        ShouldRefuse<Proto.ApplyServiceEditsRequest>(
            RegisteredRequestParser.SignedIn(), new RefusedMessage(ApplyServiceEdits, GrpcWireMessages.Repeat(layer, 2), TooManyFeatures));
    }

    [UnitTest]
    public void ApplyServiceEdits_MoreLayersThanEdits_IsRefused()
        => ShouldRefuse<Proto.ApplyServiceEditsRequest>(
            RegisteredRequestParser.SignedIn(),
            new RefusedMessage(
                ApplyServiceEdits,
                GrpcWireMessages.EmptyEntries(field: 2, count: AnonymousEntryCount),
                "Too many edits in a single request. Maximum per request: 2500."));

    public static TheoryData<string> NestedEntries() => [.. NestedContent.Keys];

    [UnitTheory]
    [MemberData(nameof(NestedEntries))]
    public void ApplyEdits_OneFeatureBeyondTheEntryLimit_IsRefused(string entries)
    {
        var createContent = NestedContent[entries];

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.SignedIn(),
            new RefusedMessage(
                ApplyEdits,
                GrpcWireMessages.Entry(Adds, createContent(EntryCount)),
                TooManyEntries));
        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(
                ApplyEdits,
                GrpcWireMessages.Entry(Adds, createContent(AnonymousEntryCount / 5)),
                TooManyEntriesWithoutIdentity));
    }

    private static readonly Dictionary<string, Func<int, byte[]>> NestedContent = new()
    {
        ["attributes"] = count => GrpcWireMessages.EmptyEntries(Attributes, count),
        ["named attributes"] = NamedAttributes,
        ["positional attributes"] = count => GrpcWireMessages.EmptyEntries(AttributeValues, count),
        ["points"] = count => Shape(2, GrpcWireMessages.EmptyEntries(field: 1, count)),
        ["paths"] = count => Shape(3, GrpcWireMessages.EmptyEntries(field: 1, count)),
        ["coordinates"] = count => Shape(3, GrpcWireMessages.Entry(1, GrpcWireMessages.EmptyEntries(field: 1, count))),
        ["polygons"] = count => Shape(5, GrpcWireMessages.EmptyEntries(field: 1, count)),
        ["undefined fields"] = count => GrpcWireMessages.EmptyEntries(UndefinedField, count),
        ["identifiers written as text"] = count => GrpcWireMessages.EmptyEntries(Proto.Feature.IdFieldNumber, count),
        ["undefined groups"] = UndefinedGroups,
        ["groups named like attributes"] = count => GroupOf(GrpcWireMessages.EmptyEntries(Attributes, count)),
    };

    private static byte[] Shape(int field, byte[] content)
        => GrpcWireMessages.Entry(Geometry, GrpcWireMessages.Entry(field, content));

    private static byte[] NamedAttributes(int count)
        => GrpcWireMessages.Write(output =>
        {
            for (var index = 0; index < count; index++)
            {
                output.WriteTag(Attributes, WireFormat.WireType.LengthDelimited);
                output.WriteLength(6);
                output.WriteTag(1, WireFormat.WireType.LengthDelimited);
                output.WriteString(index.ToString("x4", CultureInfo.InvariantCulture)[^4..]);
            }
        });

    private static byte[] UndefinedGroups(int count) => GrpcWireMessages.Repeat(GroupOf([]), count);

    private static byte[] GroupOf(byte[] content)
        => [
            .. GrpcWireMessages.Write(output => output.WriteTag(UndefinedField, WireFormat.WireType.StartGroup)),
            .. content,
            .. GrpcWireMessages.Write(output => output.WriteTag(UndefinedField, WireFormat.WireType.EndGroup)),
        ];

    [UnitTest]
    public void SubmitJob_PlanBeyondTheEntryLimit_IsRefused()
    {
        ShouldRefuse<Proto.SubmitJobRequest>(
            RegisteredRequestParser.SignedIn(),
            new RefusedMessage(
                SubmitJob,
                GrpcWireMessages.Entry(Plan, GrpcWireMessages.EmptyEntries(Steps, EntryCount)),
                TooManyEntries));
        ShouldRefuse<Proto.SubmitJobRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(
                SubmitJob,
                GrpcWireMessages.Entry(Plan, GrpcWireMessages.EmptyEntries(Steps, AnonymousEntryCount)),
                TooManyEntriesWithoutIdentity));
    }

    [UnitTest]
    public void ApplyEdits_FeatureLimitWithLargeGeometries_IsParsedAndConverted()
    {
        const int featureLimit = 500;
        var request = GrpcLargeEdits.Create(featureLimit);
        var message = request.ToByteArray();
        message.Length.Should().BeInRange(15_500_000, RegisteredRequestParser.MaxMessageBytes);

        var parsed = RegisteredRequestParser.SignedIn().Parse<Proto.ApplyEditsRequest>(ApplyEdits, message);

        parsed.Should().Be(request);
        GrpcConversionHelpers.ToFeatureEditBatch(parsed).Creates.Should().HaveCount(featureLimit);
    }

    [UnitTest]
    public void ApplyEdits_MessageFullOfCoordinates_IsParsed()
    {
        var path = new Proto.CoordinateSequence();
        path.Coords.AddRange(Enumerable.Range(1, 760_000).Select(static index => new Proto.Coordinate { X = index, Y = -index }));
        var request = new Proto.ApplyEditsRequest
        {
            Adds = { new Proto.Feature { Geometry = new() { Polyline = new() { Paths = { path } } } } },
        };

        RegisteredRequestParser.SignedIn().Parse<Proto.ApplyEditsRequest>(ApplyEdits, request.ToByteArray())
            .Should().Be(request);
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4096)]
    public void ApplyEdits_EveryFieldKind_IsParsedUnchanged(int segmentLength)
    {
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "roads",
            LayerId = 4,
            RollbackOnFailure = true,
            IdempotencyKey = "key",
            Deletes = { 1, 300, -5, long.MaxValue },
            Updates =
            {
                new Proto.Feature
                {
                    Id = 9,
                    GlobalId = "a",
                    Attributes =
                    {
                        ["name"] = new() { StringValue = "é" },
                        ["size"] = new() { DoubleValue = 1.5 },
                        ["code"] = new() { FloatValue = 2.5f },
                        ["data"] = new() { BytesValue = ByteString.CopyFromUtf8("bytes") },
                    },
                    Geometry = new() { Point = new() { X = 1, Y = 2, Z = 3 } },
                },
            },
        };

        RegisteredRequestParser.Anonymous().Parse<Proto.ApplyEditsRequest>(ApplyEdits, GrpcWireMessages.Split(request.ToByteArray(), segmentLength))
            .Should().Be(request);
    }

    [UnitTest]
    public void ApplyEdits_PackedDeletesOverSeveralSegmentsBeyondTheFeatureLimit_IsRefused()
    {
        var message = GrpcWireMessages.Entry(Deletes, GrpcWireMessages.Repeat([0x81, 0x01], 501));

        Refusal(() => RegisteredRequestParser.SignedIn().Parse<Proto.ApplyEditsRequest>(ApplyEdits, GrpcWireMessages.Split(message, 7)))
            .Should().Be(TooManyFeatures);
    }

    [UnitTest]
    public void ApplyEdits_TruncatedMessage_IsRefused()
    {
        var message = GrpcWireMessages.Entry(Adds, [1, 2, 3, 4]);

        Refusal(() => RegisteredRequestParser.SignedIn().Parse<Proto.ApplyEditsRequest>(ApplyEdits, message[..^2]))
            .Should().Be(Malformed);
    }

    [UnitTest]
    public void ApplyEdits_UnreadableTagInAMapEntryBeforeTheEdits_IsRefused()
    {
        byte[] message =
        [
            .. GrpcWireMessages.Entry(Adds, GrpcWireMessages.Entry(Attributes, _unreadableTag)),
            .. GrpcWireMessages.EmptyEntries(Adds, 400_000),
        ];

        ShouldRefuse<Proto.ApplyEditsRequest>(RegisteredRequestParser.Anonymous(), new RefusedMessage(ApplyEdits, message, Malformed));
    }

    [UnitTest]
    public void SubmitJob_UnreadableTagInAMapEntryBeforeTheSteps_IsRefused()
    {
        var step = GrpcWireMessages.Entry(Proto.PlanStep.InputsFieldNumber, _unreadableTag);
        byte[] steps = [.. GrpcWireMessages.Entry(Steps, step), .. GrpcWireMessages.EmptyEntries(Steps, 400_000)];

        ShouldRefuse<Proto.SubmitJobRequest>(
            RegisteredRequestParser.Anonymous(), new RefusedMessage(SubmitJob, GrpcWireMessages.Entry(Plan, steps), Malformed));
    }

    [UnitTest]
    public void ApplyEdits_RepeatedGeometryKind_IsRefused()
    {
        const int polyline = 3;
        byte[] geometry =
        [
            .. GrpcWireMessages.Entry(polyline, GrpcWireMessages.EmptyEntries(field: 1, count: 50_000)),
            .. GrpcWireMessages.EmptyEntries(polyline, 1_000),
        ];

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(ApplyEdits, GrpcWireMessages.Entry(Adds, GrpcWireMessages.Entry(Geometry, geometry)), SetTwice(_geometryKind)));
    }

    [UnitTest]
    public void ApplyEdits_GeometryKindsAlternating_IsRefused()
    {
        byte[] kinds = [.. GrpcWireMessages.Entry(3, []), .. GrpcWireMessages.Entry(5, [])];
        var feature = GrpcWireMessages.Entry(Geometry, GrpcWireMessages.Repeat(kinds, 50_000));

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(ApplyEdits, GrpcWireMessages.Entry(Adds, feature), SetTwice(_geometryKind)));
    }

    [UnitTest]
    public void ApplyEdits_GeometryKindRepeatedOverSeveralGeometries_IsRefused()
    {
        var geometry = GrpcWireMessages.Entry(Geometry, GrpcWireMessages.Entry(3, GrpcWireMessages.EmptyEntries(field: 1, count: 1)));
        var feature = GrpcWireMessages.Repeat(geometry, 50_000);

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(ApplyEdits, GrpcWireMessages.Entry(Adds, feature), SetTwice("geometry")));
    }

    [UnitTest]
    public void ApplyEdits_SameGeometryKindInEveryFeature_IsParsed()
    {
        var feature = GrpcWireMessages.Entry(Adds, GrpcWireMessages.Entry(Geometry, GrpcWireMessages.Entry(3, [])));

        RegisteredRequestParser.Anonymous().Parse<Proto.ApplyEditsRequest>(ApplyEdits, GrpcWireMessages.Repeat(feature, 500))
            .Adds.Should().HaveCount(500);
    }

    [UnitTest]
    public void SubmitJob_RepeatedPlan_IsRefused()
    {
        byte[] message =
        [
            .. GrpcWireMessages.Entry(Plan, GrpcWireMessages.EmptyEntries(Steps, 50_000)),
            .. GrpcWireMessages.EmptyEntries(Plan, 100_000),
        ];

        ShouldRefuse<Proto.SubmitJobRequest>(
            RegisteredRequestParser.Anonymous(), new RefusedMessage(SubmitJob, message, SetTwice("plan")));
    }

    private static string SetTwice(string field) => $"Field '{field}' is set more than once in a message.";

    [UnitTest]
    public void ApplyEdits_AnonymousMessageOverTheReadOnlyCeiling_IsRefused()
    {
        var message = new Proto.ApplyEditsRequest { ServiceId = new string('s', 1_048_577) }.ToByteArray();

        Refusal(() => RegisteredRequestParser.Anonymous().Parse<Proto.ApplyEditsRequest>(ApplyEdits, message))
            .Should().Be("Received message exceeds the maximum message size of 1048576 bytes.");
        RegisteredRequestParser.SignedIn().Parse<Proto.ApplyEditsRequest>(ApplyEdits, message)
            .ServiceId.Should().HaveLength(1_048_577);
    }

    private sealed record RefusedMessage(string Method, byte[] Content, string Refusal);

    private static void ShouldRefuse<TRequest>(RegisteredRequestParser parser, RefusedMessage message)
        where TRequest : class
    {
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        string? actual = null;
        try
        {
            _ = parser.Parse<TRequest>(message.Method, message.Content);
        }
        catch (RpcException exception)
        {
            actual = exception.Status.Detail;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        using var scope = new AssertionScope();
        actual.Should().Be(message.Refusal);
        allocated.Should().BeLessThan(RefusalAllocationLimit);
    }

    private static string Refusal(Action parse) => parse.Should().Throw<RpcException>().Which.Status.Detail;
}
