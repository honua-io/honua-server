// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

// A value read over gRPC can be written back unchanged, and a rejected row is reported as that row.
[Protocol(TestProtocols.Grpc)]
[Operation(Operations.ApplyEdits)]
public sealed class GrpcEditAttributeRoundTripTests : IDisposable
{
    private const long StoredId = 11;
    private const string Endpoint = "POST /grpc/geospatial.v1.FeatureService/ApplyEdits";
    private static readonly DateTime StoredInstant = new(2026, 3, 4, 5, 6, 7, 890, DateTimeKind.Utc);

    private readonly List<FeatureEditBatch> _written = [];
    private readonly GrpcApplyEditsReceipts _receipts = new();

    public void Dispose() => _receipts.Dispose();

    private sealed record RoundTripCase(string Field, object? Stored, object? Expected);

    private static readonly Dictionary<string, RoundTripCase> Cases = new()
    {
        ["integer"] = new("i32", 42, 42),
        ["integer zero"] = new("i32", 0, 0),
        ["integer null"] = new("i32", null, null),
        ["small integer"] = new("i32", (short)7, 7),
        ["big integer"] = new("i64", 9_007_199_254_740_993L, 9_007_199_254_740_993L),
        ["double"] = new("f64", 1.5, 1.5),
        ["float"] = new("f32", 2.5f, 2.5f),
        ["boolean false"] = new("flag", false, false),
        ["string empty"] = new("label", string.Empty, string.Empty),
        ["string null"] = new("label", null, null),
        ["decimal exact"] = new("amount", "12345678901234567890.123456789", "12345678901234567890.123456789"),
        ["timestamp with zone"] = new("stamp", "2026-03-04T05:06:07.123456+05:30", "2026-03-04T05:06:07.123456+05:30"),
        ["timestamp"] = new("at", StoredInstant, "2026-03-04T05:06:07.89Z"),
        ["timestamp as offset"] = new("at", new DateTimeOffset(StoredInstant), "2026-03-04T05:06:07.89Z"),
        ["date as date"] = new("day", new DateOnly(2026, 3, 4), "2026-03-04"),
        ["date as timestamp"] = new("day", new DateTime(2026, 3, 4), "2026-03-04"),
        ["time"] = new("clock", new TimeOnly(5, 6, 7, 250), "05:06:07.25"),
        ["time as interval"] = new("clock", new TimeSpan(5, 6, 7), "05:06:07"),
        ["uuid"] = new("uid", Guid.Parse("7d9f4c1e-2b3a-4c5d-8e9f-0a1b2c3d4e5f"), "7d9f4c1e-2b3a-4c5d-8e9f-0a1b2c3d4e5f"),
        ["bytes"] = new("blob", new byte[] { 0, 1, 255 }, new byte[] { 0, 1, 255 }),
    };

    public static TheoryData<string> CaseNames() => [.. Cases.Keys];

    [UnitTheory]
    [MemberData(nameof(CaseNames))]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_ValueAsReadOverGrpc_IsWrittenBackUnchanged(string caseName)
    {
        var (field, stored, expected) = Cases[caseName];
        var read = GrpcConversionHelpers.ToProtoFeature(
            Feature.Create(StoredId, null, ImmutableDictionary<string, object?>.Empty.Add(field, stored)),
            includeGeometry: false,
            fields: TypedResource().SchemaFields);
        var update = new Proto.Feature { Id = StoredId, Attributes = { [field] = read.Attributes[field] } };

        var response = await Harness().Service.ApplyEdits(Atomic(updates: [update]), Context());

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        _written.Should().ContainSingle().Which.Updates.Should().ContainSingle()
            .Which.Attributes[field].Should().BeEquivalentTo(expected, options => options.RespectingRuntimeTypes());
    }

    private static JsonElement JsonDocumentText(string json) => JsonElement.Parse(json);

    public static TheoryData<string> JsonTexts() =>
        ["{\"a\":1,\"b\":[true,null]}", "[1,\"x\"]", "\"plain\"", "\"[]\"", "1.10", "12345678901234567890.5", "false", "null"];

    [UnitTheory]
    [MemberData(nameof(JsonTexts))]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_JsonValueAsReadOverGrpc_IsWrittenBackUnchanged(string json)
    {
        var read = GrpcConversionHelpers.ToProtoFeature(
            Feature.Create(StoredId, null, ImmutableDictionary<string, object?>.Empty.Add("doc", JsonDocumentText(json))),
            includeGeometry: false,
            fields: TypedResource().SchemaFields);
        read.Attributes["doc"].JsonValue.Should().Be(json);
        var update = new Proto.Feature { Id = StoredId, Attributes = { ["doc"] = read.Attributes["doc"] } };

        var response = await Harness().Service.ApplyEdits(Atomic(updates: [update]), Context());

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        var written = _written.Should().ContainSingle().Which.Updates.Should().ContainSingle().Which.Attributes["doc"];
        JsonSerializer.Serialize(written).Should().Be(json);
    }

    [UnitTest]
    public void ToProtoFeature_JsonFieldHeldAsObjects_IsReadAsOneJsonValue()
    {
        var stored = new Dictionary<string, object?>
        {
            ["a"] = 1L,
            ["b"] = new object?[] { true, null, 1.5, "x" },
            ["at"] = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc),
            ["raw"] = new byte[] { 1, 2 },
        };

        var read = GrpcConversionHelpers.ToProtoFeature(
            Feature.Create(StoredId, null, ImmutableDictionary<string, object?>.Empty.Add("doc", stored)),
            includeGeometry: false,
            fields: TypedResource().SchemaFields);

        read.Attributes["doc"].JsonValue.Should().Be("{\"a\":1,\"b\":[true,null,1.5,\"x\"],\"at\":\"2026-12-04T00:00:00Z\",\"raw\":\"AQI=\"}");
    }

    [UnitTest]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_JsonValueThatIsNotOneJsonValue_FailsOnlyItsRow()
    {
        var invalid = Add("doc", new Proto.AttributeValue { JsonValue = "{\"a\":1} 2" });

        var response = await Harness().Service.ApplyEdits(PerRow(adds: [Valid("first"), invalid]), Context());

        response.AddResults.Select(static result => result.Success).Should().Equal(true, false);
        response.AddResults[1].Error.Message.Should().Contain("'doc'");
    }

    [UnitTest]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_JsonValueForANonJsonField_IsRefusedBeforeWrites()
    {
        var exception = await CallAsync(Atomic(adds: [Add("label", new Proto.AttributeValue { JsonValue = "\"text\"" })]));

        exception!.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        exception.Status.Detail.Should().Contain("'label'");
        _written.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_StringValueForAJsonField_IsStillStoredAsAJsonString()
    {
        var response = await Harness().Service.ApplyEdits(Atomic(adds: [Add("doc", new Proto.AttributeValue { StringValue = "plain" })]), Context());

        response.AddResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        JsonSerializer.Serialize(_written.Should().ContainSingle().Which.Creates.Single().Attributes["doc"]).Should().Be("\"plain\"");
    }

    [UnitTheory]
    [InlineData("at", "2026-03-04T05:06:07.89Z")]
    [InlineData("day", "2026-03-04")]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_EpochMillisecondsForDateField_IsStoredAsThatInstant(string field, string expected)
    {
        var epoch = new DateTimeOffset(StoredInstant).ToUnixTimeMilliseconds();
        var asInt64 = Add(field, new Proto.AttributeValue { Int64Value = epoch });
        var asDatetime = Add(field, new Proto.AttributeValue { DatetimeValue = epoch });

        var response = await Harness().Service.ApplyEdits(Atomic(adds: [asInt64, asDatetime]), Context());

        response.AddResults.Select(static result => result.Success).Should().Equal(true, true);
        _written.Should().ContainSingle().Which.Creates.Select(feature => feature.Attributes[field])
            .Should().Equal(expected, expected);
    }

    [UnitTheory]
    [InlineData(long.MaxValue)]
    [InlineData(-62_135_596_800_001L)]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_EpochMillisecondsOutsideTheDateRange_IsRejectedWithTheRange(long epoch)
    {
        var exception = await CallAsync(Atomic(adds: [Add("at", new Proto.AttributeValue { Int64Value = epoch })]));

        exception!.StatusCode.Should().Be(StatusCode.InvalidArgument);
        exception.Status.Detail.Should().Contain("'at'").And.Contain("253402300799999");
        _written.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_InvalidRowWithoutRollback_FailsOnlyThatRowAndNamesTheField()
    {
        var request = PerRow(adds: [Valid("first"), Invalid(), Valid("last")]);

        var response = await Harness().Service.ApplyEdits(request, Context());

        response.AddResults.Select(static result => result.Success).Should().Equal(true, false, true);
        response.AddResults[1].Error.Message.Should().Contain("'i32'");
        _written.Should().ContainSingle().Which.Creates.Select(static feature => feature.Attributes["label"])
            .Should().Equal("first", "last");
    }

    [UnitTest]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_InvalidRowWithRollback_FailsTheCallAndNamesTheRowAndField()
    {
        var update = new Proto.Feature { Id = StoredId, Attributes = { ["i32"] = new Proto.AttributeValue { StringValue = "x" } } };

        var add = await CallAsync(Atomic(adds: [Valid("first"), Invalid()]));
        var updated = await CallAsync(Atomic(updates: [update]));

        add!.StatusCode.Should().Be(StatusCode.InvalidArgument);
        add.Status.Detail.Should().StartWith("adds[1]: ").And.Contain("'i32'");
        updated!.Status.Detail.Should().StartWith("updates[0]: ").And.Contain("'i32'");
        _written.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_InvalidUpdateSharingAValidUpdatesTarget_FailsOnlyItsOwnRow()
    {
        var valid = new Proto.Feature { Id = StoredId, Attributes = { ["label"] = new Proto.AttributeValue { StringValue = "kept" } } };
        var invalid = new Proto.Feature { Id = StoredId, Attributes = { ["i32"] = new Proto.AttributeValue { StringValue = "x" } } };

        var response = await Harness().Service.ApplyEdits(PerRow(updates: [valid, invalid]), Context());

        response.UpdateResults.Select(static result => result.Success).Should().Equal(true, false);
        response.UpdateResults[1].Error.Message.Should().Contain("'i32'");
        _written.Should().ContainSingle().Which.Updates.Should().ContainSingle()
            .Which.Attributes["label"].Should().Be("kept");
    }

    [UnitTest]
    [Endpoint(Endpoint)]
    public async Task ApplyEdits_OutOfRangeDatetimeWithoutRollback_FailsOnlyThatRow()
    {
        var outOfRange = Add("at", new Proto.AttributeValue { DatetimeValue = long.MaxValue });

        var response = await Harness().Service.ApplyEdits(PerRow(adds: [Valid("first"), outOfRange]), Context());

        response.AddResults.Select(static result => result.Success).Should().Equal(true, false);
        response.AddResults[1].Error.Message.Should().Contain("'at'");
        _written.Should().ContainSingle().Which.Creates.Should().ContainSingle();
    }

    private static Proto.Feature Valid(string label)
        => Add("label", new Proto.AttributeValue { StringValue = label });

    private static Proto.Feature Invalid()
        => Add("i32", new Proto.AttributeValue { StringValue = "not a number" });

    private static Proto.Feature Add(string field, Proto.AttributeValue value)
        => new() { Attributes = { [field] = value } };

    private static Proto.ApplyEditsRequest Atomic(Proto.Feature[]? adds = null, Proto.Feature[]? updates = null)
    {
        var request = PerRow(adds, updates);
        request.RollbackOnFailure = true;
        return request;
    }

    private static Proto.ApplyEditsRequest PerRow(Proto.Feature[]? adds = null, Proto.Feature[]? updates = null)
    {
        var request = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0 };
        request.Adds.AddRange(adds ?? []);
        request.Updates.AddRange(updates ?? []);
        return request;
    }

    private async Task<RpcException?> CallAsync(Proto.ApplyEditsRequest request)
    {
        try
        {
            await Harness().Service.ApplyEdits(request, Context());
            return null;
        }
        catch (RpcException exception)
        {
            return exception;
        }
    }

    private GrpcApplyEditsIdempotencyTests.ServiceHarness? _harness;

    private GrpcApplyEditsIdempotencyTests.ServiceHarness Harness()
        => _harness ??= new(
            _receipts,
            new GrpcApplyEditsIdempotencyTests.ServiceHarness.HarnessParts(StoredRowReader(), RecordingWriter())
            {
                Resource = TypedResource(),
            });

    private ServerCallContext Context()
        => Harness().Context(GrpcApplyEditsIdempotencyTests.Subject("editor", issuer: "https://issuer-a.example"), tenantId: null);

    private static IFeatureReader StoredRowReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), StoredId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<Feature?>(
            Feature.Create(StoredId, null, ImmutableDictionary<string, object?>.Empty.Add("label", "stored"))));
        return reader;
    }

    private IFeatureWriter RecordingWriter()
    {
        FeatureEditResult Write(FeatureEditBatch batch)
        {
            _written.Add(batch);
            return FeatureEditResult.Success(
                batch.Creates.Length,
                batch.Updates.Length,
                0,
                createResults: [.. batch.Creates.Select(static (_, index) => EditOperationResult.Success(500 + index))],
                updateResults: [.. batch.Updates.Select(static update => EditOperationResult.Success(update.Id))]);
        }

        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call => Task.FromResult(Write(call.ArgAt<FeatureEditBatch>(1))));
        return writer;
    }

    private static MetadataV2Object TypedResource()
    {
        var resource = GrpcApplyEditsIdempotencyTests.ServiceHarness.CreateResource();
        return resource with
        {
            SchemaFields =
            [
                .. resource.SchemaFields.Where(static field => field.Name != "label"),
                Field("label", MetadataV2FieldType.String),
                Field("i32", MetadataV2FieldType.Integer),
                Field("i64", MetadataV2FieldType.BigInteger),
                Field("f64", MetadataV2FieldType.Double),
                Field("f32", MetadataV2FieldType.Float),
                Field("flag", MetadataV2FieldType.Boolean),
                Field("amount", MetadataV2FieldType.Decimal),
                Field("stamp", MetadataV2FieldType.TimestampOffset),
                Field("at", MetadataV2FieldType.DateTime),
                Field("day", MetadataV2FieldType.Date),
                Field("clock", MetadataV2FieldType.Time),
                Field("uid", MetadataV2FieldType.Uuid),
                Field("blob", MetadataV2FieldType.Binary),
                Field("doc", MetadataV2FieldType.Json),
            ],
        };
    }

    private static MetadataV2Field Field(string name, MetadataV2FieldType type)
        => new() { Name = name, Type = type, Nullable = true };
}
