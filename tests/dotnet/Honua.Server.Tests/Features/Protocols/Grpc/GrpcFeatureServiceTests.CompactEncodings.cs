// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.IO;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public partial class GrpcFeatureServiceTests
{
    private static readonly WKTReader _compactWktReader = new();

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithUsePackedCoordinates_EncodesPackedOrdinatesAndLeavesCoordsEmpty()
    {
        var polygon = _compactWktReader.Read("POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0), (2 2, 2 3, 3 3, 2 2))");
        var wkb = new WKBWriter().Write(polygon);
        var features = ImmutableArray.Create(
            Feature.Create(7, wkb, ImmutableDictionary<string, object?>.Empty.Add("name", "Parcel")));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnGeometry = true,
            UsePackedCoordinates = true,
        };

        using var callContext = CreateCallContext();
        var response = await _sut.QueryFeatures(request, callContext);

        response.Features.Should().ContainSingle();
        var rings = response.Features[0].Geometry.Polygon.Rings;
        rings.Should().HaveCount(2);
        rings[0].Coords.Should().BeEmpty();
        rings[0].Stride.Should().Be(2u);
        rings[0].HasZ.Should().BeFalse();
        rings[0].HasM.Should().BeFalse();
        rings[0].Ordinates.Should().Equal(0, 0, 10, 0, 10, 10, 0, 10, 0, 0);
        rings[1].Coords.Should().BeEmpty();
        rings[1].Stride.Should().Be(2u);
        rings[1].Ordinates.Should().Equal(2, 2, 2, 3, 3, 3, 2, 2);
        GrpcPackedOrdinates.Decode(rings[0]).Should().HaveCount(5);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithUsePackedCoordinatesAndSimplification_UsesPackedNtsPath()
    {
        var line = _compactWktReader.Read("LINESTRING Z (0 0 10, 0.5 0.0000001 15, 1 0 20)");
        line.SRID = 4326;
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true, emitZ: true, emitM: false).Write(line);
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(1, wkb)]));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnGeometry = true,
            MaxAllowableOffset = 100,
            UsePackedCoordinates = true,
        };

        using var callContext = CreateCallContext();
        var response = await _sut.QueryFeatures(request, callContext);

        var path = response.Features.Single().Geometry.Polyline.Paths.Single();
        path.Coords.Should().BeEmpty();
        path.Stride.Should().Be(3u);
        path.HasZ.Should().BeTrue();
        path.HasM.Should().BeFalse();
        path.Ordinates.Should().HaveCount(6);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithUsePositionalAttributes_AlignsValuesWithDeclaredResponseFields()
    {
        var resource = CreateCompactEncodingResource();
        var triple = CreateTriple(CreateService("compact"), resource);
        _resourceValidator.ValidateServiceLayerV2Async("compact", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple));

        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("name", "Harbor")
            .Add("amount", "12.50")
            .Add("secret_note", "hidden");
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(42, null, attributes)]));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "compact",
            LayerId = 0,
            OutFields = { "amount", "missing_value" },
            UsePositionalAttributes = true,
        };

        using var callContext = CreateCallContext();
        var response = await _sut.QueryFeatures(request, callContext);

        response.Fields.Select(static field => field.Name).Should().Equal("objectid", "amount", "missing_value");
        var feature = response.Features.Single();
        feature.Id.Should().Be(42);
        feature.Attributes.Should().BeEmpty();
        feature.AttributeValues.Should().HaveCount(3);
        feature.AttributeValues[0].Int32Value.Should().Be(42);
        feature.AttributeValues[1].DecimalValue.Should().Be("12.50");
        feature.AttributeValues[2].ValueCase.Should().Be(Proto.AttributeValue.ValueOneofCase.NullValue);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithUsePositionalAttributesAndDistinct_OmitsUnrequestedObjectId()
    {
        var attrs = ImmutableDictionary<string, object?>.Empty.Add("name", "Honolulu");
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(0, null, attrs)]));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            OutFields = { "name" },
            ReturnDistinct = true,
            UsePositionalAttributes = true,
        };

        using var callContext = CreateCallContext();
        var response = await _sut.QueryFeatures(request, callContext);

        response.Fields.Select(static field => field.Name).Should().Equal("name");
        var feature = response.Features.Single();
        feature.Attributes.Should().BeEmpty();
        feature.AttributeValues.Should().ContainSingle();
        feature.AttributeValues[0].StringValue.Should().Be("Honolulu");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_WithBothCompactFlags_EncodesPackedCoordsAndPositionalAttributesAcrossPages()
    {
        var line1 = new WKBWriter().Write(_compactWktReader.Read("LINESTRING (0 0, 1 2)"));
        var line2 = new WKBWriter().Write(_compactWktReader.Read("LINESTRING (3 4, 5 6)"));
        var features = new[]
        {
            Feature.Create(1, line1, ImmutableDictionary<string, object?>.Empty.Add("name", "First")),
            Feature.Create(2, line2, ImmutableDictionary<string, object?>.Empty),
        }.ToAsyncEnumerable();
        _streamingStore.StreamFeaturesAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(features);

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnGeometry = true,
            UsePackedCoordinates = true,
            UsePositionalAttributes = true,
        };

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        using var receipts = new GrpcApplyEditsReceipts();
        using var callContext = CreateCallContext();
        await CreateCompactStreamingService(batchSize: 1, receipts).QueryFeaturesStream(request, writer, callContext);

        writer.Pages.Should().HaveCount(2);
        writer.Pages[0].Fields.Select(static field => field.Name).Should().Equal("objectid", "name");
        writer.Pages[1].Fields.Should().BeEmpty();
        AssertCompactStreamFeature(writer.Pages[0].Features.Single(), new ExpectedCompactFeature(1, "First", [0, 0, 1, 2]));
        AssertCompactStreamFeature(writer.Pages[1].Features.Single(), new ExpectedCompactFeature(2, null, [3, 4, 5, 6]));
    }

    private sealed record ExpectedCompactFeature(int Id, string? Name, double[] Ordinates);

    private static void AssertCompactStreamFeature(Proto.Feature feature, ExpectedCompactFeature expected)
    {
        feature.Attributes.Should().BeEmpty();
        feature.AttributeValues.Should().HaveCount(2);
        feature.AttributeValues[0].Int32Value.Should().Be(expected.Id);
        if (expected.Name is null)
        {
            feature.AttributeValues[1].ValueCase.Should().Be(Proto.AttributeValue.ValueOneofCase.NullValue);
        }
        else
        {
            feature.AttributeValues[1].StringValue.Should().Be(expected.Name);
        }

        var path = feature.Geometry.Polyline.Paths.Single();
        path.Coords.Should().BeEmpty();
        path.Stride.Should().Be(2u);
        path.Ordinates.Should().Equal(expected.Ordinates);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithCompactFlagsDisabled_PreservesLegacyCoordsAndNamedAttributes()
    {
        var wkb = new WKBWriter().Write(_compactWktReader.Read("LINESTRING (1 2, 3 4)"));
        var attrs = ImmutableDictionary<string, object?>.Empty.Add("name", "Legacy");
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(5, wkb, attrs)]));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnGeometry = true,
        };

        using var callContext = CreateCallContext();
        var response = await _sut.QueryFeatures(request, callContext);

        var feature = response.Features.Single();
        feature.AttributeValues.Should().BeEmpty();
        feature.Attributes["name"].StringValue.Should().Be("Legacy");
        var path = feature.Geometry.Polyline.Paths.Single();
        path.Ordinates.Should().BeEmpty();
        path.Stride.Should().Be(0u);
        path.Coords.Should().HaveCount(2);
    }

    private HonuaFeatureService CreateCompactStreamingService(int batchSize, GrpcApplyEditsReceipts receipts)
        => CreateServiceWithGrpcOptions(new GrpcOptions { StreamBatchSize = batchSize }, receipts);

    private HonuaFeatureService CreateServiceWithGrpcOptions(GrpcOptions grpcOptions, GrpcApplyEditsReceipts receipts)
        => new(
            _resourceValidator,
            _featureReader,
            _featureWriter,
            _streamingStore,
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(_crsDetectionService, _crsRegistry),
            new FeatureMutationEventService(
                _featureChangeEventPublisher,
                outboxCapabilityProvider: _outboxCapabilityProvider),
            Options.Create(new LimitsOptions()),
            Options.Create(grpcOptions),
            NullLogger<HonuaFeatureService>.Instance,
            receipts);

    private static MetadataV2Object CreateCompactEncodingResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource-compact", Name = "compact" },
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Polygon,
                SpatialReference = MetadataV2SpatialReference.Wgs84,
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.Decimal, Nullable = true },
                new MetadataV2Field { Name = "missing_value", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "secret_note", Type = MetadataV2FieldType.String, Nullable = true, Hidden = true },
            ],
        };
}
