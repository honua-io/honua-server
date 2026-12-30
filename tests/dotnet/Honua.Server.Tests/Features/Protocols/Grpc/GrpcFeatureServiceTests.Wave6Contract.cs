// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcFeatureServiceTests
{
    [UnitTheory]
    [InlineData(-1, 0, "positive")]
    [InlineData(108001, 0, "out_sr")]
    [InlineData(108001, 4326, "without reprojection")]
    [InlineData(999999, 4269, "not supported")]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [Operation(Operations.Query)]
    public async Task QueryFeatures_WithInvalidDatumTransformation_ThrowsInvalidArgument(
        int datumWkid,
        int outSrid,
        string expectedDetail)
    {
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            DatumTransformationWkid = datumWkid
        };
        if (outSrid > 0)
        {
            request.OutSr = new Proto.SpatialReference { Wkid = outSrid };
        }

        var act = () => _sut.QueryFeatures(request, CreateCallContext());

        var ex = (await act.Should().ThrowAsync<RpcException>()).Which;
        ex.StatusCode.Should().Be(StatusCode.InvalidArgument);
        ex.Status.Detail.Should().Contain(expectedDetail);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [Operation(Operations.Query)]
    public async Task QueryFeatures_WithSupportedDatumTransformation_SetsOutputSelection()
    {
        FeatureQuery? captured = null;
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.ArgAt<FeatureQuery>(1);
                return QueryResult<Feature>.Create(0, ImmutableArray<Feature>.Empty);
            });

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            OutSr = new Proto.SpatialReference { Wkid = 4269 },
            DatumTransformationWkid = 108001
        };

        await _sut.QueryFeatures(request, CreateCallContext());

        captured.Should().NotBeNull();
        captured!.Value.OutputDatumTransformation.Should().NotBeNull();
        captured.Value.OutputDatumTransformation!.Wkid.Should().Be(108001);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [Operation(Operations.Query)]
    public void ToProtoFeature_DateTimeTextAndBinaryBase64_UseTypedWireCases()
    {
        var expectedInstant = new DateTimeOffset(2026, 3, 4, 5, 6, 7, 890, TimeSpan.Zero);
        var rawBytes = new byte[] { 1, 2, 3, 250 };
        var base64 = Convert.ToBase64String(rawBytes);
        IReadOnlyList<MetadataV2Field> fields =
        [
            new() { Name = "event_time", Type = MetadataV2FieldType.DateTime },
            new() { Name = "event_json_time", Type = MetadataV2FieldType.DateTime },
            new() { Name = "payload", Type = MetadataV2FieldType.Binary },
            new() { Name = "payload_json", Type = MetadataV2FieldType.Binary },
            new() { Name = "payload_mem", Type = MetadataV2FieldType.Binary },
        ];
        var feature = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("event_time", "2026-03-04T05:06:07.890Z")
                .Add("event_json_time", JsonSerializer.SerializeToElement("2026-03-04T05:06:07.890Z"))
                .Add("payload", base64)
                .Add("payload_json", JsonSerializer.SerializeToElement(base64))
                .Add("payload_mem", new ReadOnlyMemory<byte>(rawBytes)));

        var proto = GrpcConversionHelpers.ToProtoFeature(feature, fields: fields);

        proto.Attributes["event_time"].ValueCase.Should().Be(Proto.AttributeValue.ValueOneofCase.DatetimeValue);
        proto.Attributes["event_time"].DatetimeValue.Should().Be(expectedInstant.ToUnixTimeMilliseconds());
        proto.Attributes["event_json_time"].ValueCase.Should().Be(Proto.AttributeValue.ValueOneofCase.DatetimeValue);
        proto.Attributes["event_json_time"].DatetimeValue.Should().Be(expectedInstant.ToUnixTimeMilliseconds());
        proto.Attributes["payload"].ValueCase.Should().Be(Proto.AttributeValue.ValueOneofCase.BytesValue);
        proto.Attributes["payload"].BytesValue.ToByteArray().Should().Equal(rawBytes);
        proto.Attributes["payload_json"].ValueCase.Should().Be(Proto.AttributeValue.ValueOneofCase.BytesValue);
        proto.Attributes["payload_json"].BytesValue.ToByteArray().Should().Equal(rawBytes);
        proto.Attributes["payload_mem"].ValueCase.Should().Be(Proto.AttributeValue.ValueOneofCase.BytesValue);
        proto.Attributes["payload_mem"].BytesValue.ToByteArray().Should().Equal(rawBytes);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public void ToFeatureEditBatch_UnsetAttributeOrPositionalValues_AreRefusedAndNullValueClears()
    {
        var unset = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0 };
        unset.Adds.Add(new Proto.Feature { Attributes = { ["name"] = new Proto.AttributeValue() } });
        var unsetAct = () => GrpcConversionHelpers.ToFeatureEditBatch(unset);
        unsetAct.Should().Throw<ArgumentException>().WithMessage("*value case*");

        var positional = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0 };
        positional.Adds.Add(new Proto.Feature { AttributeValues = { new Proto.AttributeValue { StringValue = "a" } } });
        var positionalAct = () => GrpcConversionHelpers.ToFeatureEditBatch(positional);
        positionalAct.Should().Throw<ArgumentException>().WithMessage("*positional*");

        var clear = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0 };
        clear.Updates.Add(new Proto.Feature
        {
            Id = 5,
            Attributes = { ["name"] = new Proto.AttributeValue { NullValue = Proto.NullValue.NullValue } }
        });
        var batch = GrpcConversionHelpers.ToFeatureEditBatch(clear);
        batch.Updates.Single().Attributes["name"].Should().BeNull();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public void ToFeatureEditBatch_UpdateObjectId_UsesFeatureIdOrObjectIdOnly()
    {
        var ordinaryIdOnly = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0 };
        ordinaryIdOnly.Updates.Add(new Proto.Feature
        {
            Attributes = { ["id"] = new Proto.AttributeValue { Int64Value = 99 } }
        });
        var missingAct = () => GrpcConversionHelpers.ToFeatureEditBatch(ordinaryIdOnly);
        missingAct.Should().Throw<ArgumentException>().WithMessage("*positive id*");

        var withFeatureId = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0 };
        withFeatureId.Updates.Add(new Proto.Feature
        {
            Id = 7,
            Attributes = { ["id"] = new Proto.AttributeValue { Int64Value = 99 } }
        });
        var withFeatureIdBatch = GrpcConversionHelpers.ToFeatureEditBatch(withFeatureId);
        withFeatureIdBatch.Updates.Single().Id.Should().Be(7);
        withFeatureIdBatch.Updates.Single().Attributes["id"].Should().Be(99L);

        var withObjectIdAttr = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0 };
        withObjectIdAttr.Updates.Add(new Proto.Feature
        {
            Attributes = { ["objectid"] = new Proto.AttributeValue { Int64Value = 12 } }
        });
        GrpcConversionHelpers.ToFeatureEditBatch(withObjectIdAttr).Updates.Single().Id.Should().Be(12);
    }
}
