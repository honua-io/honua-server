// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcMaskedFieldPredicateTests
{
    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeService")]
    public async Task DescribeMetadata_NonStreamingProvider_DoesNotAdvertiseStreaming()
    {
        _resourceValidator.ValidateServiceV2Async("test", Arg.Any<CancellationToken>())
            .Returns(Honua.Core.Features.Validation.Abstractions.ResourceValidationResult.Success(
                _service, ServiceMetadataSnapshot(1)));
        using var context = CreateCallContext(services =>
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(
                services, NSubstitute.Substitute.For<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider>()));

        var layer = await _sut.DescribeLayer(new() { ServiceId = "test", LayerId = 0 }, context);
        var service = await _sut.DescribeService(new() { ServiceId = "test" }, context);

        layer.Layer.Capabilities.Query.Should().BeTrue();
        layer.Layer.Capabilities.QueryStream.Should().BeFalse();
        service.Service.Capabilities.Query.Should().BeTrue();
        service.Service.Capabilities.QueryStream.Should().BeFalse();
        AssertNoRead();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeService")]
    public async Task DescribeService_StatesStatisticsAreNotSupportedOverGrpc()
    {
        var service = _service with
        {
            Metadata = _service.Metadata with { Description = "Road network service." }
        };
        _resourceValidator.ValidateServiceV2Async("test", Arg.Any<CancellationToken>())
            .Returns(Honua.Core.Features.Validation.Abstractions.ResourceValidationResult.Success(
                service, ServiceMetadataSnapshot(1)));
        using var context = CreateCallContext();

        var response = await _sut.DescribeService(new() { ServiceId = "test" }, context);

        response.Service.Description.Should().Be(
            $"Road network service. {Honua.Server.Features.Protocols.Grpc.HonuaFeatureService.UnsupportedStatisticsNotice}");
        AssertNoRead();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeService")]
    public async Task DescribeService_EmptyDescription_ReportsStatisticsLimitationWithoutLeadingSpace()
    {
        var service = _service with
        {
            Metadata = _service.Metadata with { Description = null }
        };
        _resourceValidator.ValidateServiceV2Async("test", Arg.Any<CancellationToken>())
            .Returns(Honua.Core.Features.Validation.Abstractions.ResourceValidationResult.Success(
                service, ServiceMetadataSnapshot(1)));
        using var context = CreateCallContext();

        var response = await _sut.DescribeService(new() { ServiceId = "test" }, context);

        response.Service.Description.Should().Be(
            Honua.Server.Features.Protocols.Grpc.HonuaFeatureService.UnsupportedStatisticsNotice);
        AssertNoRead();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    public async Task DescribeLayer_ProjectedBbox_PreservesCoordinatesAndCrs()
    {
        var triple = CreateTriple();
        var resource = triple.Resource with
        {
            Spatial = triple.Resource.Spatial! with
            {
                SpatialReference = MetadataV2SpatialReference.WebMercator,
                Bbox = new() { West = -13700000, South = 5600000, East = -13600000, North = 5700000 }
            }
        };
        _resourceValidator.ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(Honua.Core.Features.Validation.Abstractions.ResourceValidationResult.Success(triple with { Resource = resource }));
        using var context = CreateCallContext();

        var response = await _sut.DescribeLayer(new Proto.DescribeLayerRequest { ServiceId = "test", LayerId = 0 }, context);

        response.Layer.SpatialReference.Wkid.Should().Be(3857);
        response.Layer.Extent.SpatialReference.Wkid.Should().Be(3857);
        response.Layer.Extent.Xmin.Should().Be(-13700000);
        response.Layer.Extent.Ymax.Should().Be(5700000);
        AssertNoRead();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    public async Task DescribeLayer_RetainsVisibleGeometryAndOmitsHiddenGeometry()
    {
        var triple = CreateTriple();
        var resource = triple.Resource with
        {
            SchemaFields = [.. triple.Resource.SchemaFields,
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry },
                new MetadataV2Field { Name = "private_shape", Type = MetadataV2FieldType.Geography, Hidden = true }]
        };
        _resourceValidator.ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(Honua.Core.Features.Validation.Abstractions.ResourceValidationResult.Success(triple with { Resource = resource }));
        using var context = CreateCallContext();

        var response = await _sut.DescribeLayer(new Proto.DescribeLayerRequest { ServiceId = "test", LayerId = 0 }, context);

        response.Layer.Fields.Select(field => field.Definition.Name).Should().Equal("objectid", "name", "shape");
        response.Layer.Fields.Single(field => field.Definition.Name == "shape").Definition.FieldType
            .Should().Be(Proto.FieldType.Geometry);
        AssertNoRead();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    public async Task DescribeLayer_OmitsMaskedFieldsAndDoesNotReadFeatureStorage()
    {
        using var context = CreateCallContext();
        var response = await _sut.DescribeLayer(new Proto.DescribeLayerRequest
        {
            ServiceId = "test",
            LayerId = 0
        }, context);

        response.Layer.Fields.Select(field => field.Definition.Name).Should().Equal("objectid", "name");
        response.Layer.ObjectIdField.Should().Be("objectid");
        response.Layer.Capabilities.Create.Should().BeFalse("this layer has no managed storage binding");
        response.Layer.Capabilities.Query.Should().BeTrue();
        AssertNoRead();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    public async Task DescribeLayer_MaskedPrimaryKeyDoesNotLeakThroughFieldReferences()
    {
        _fieldMaskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("OBJECTID", MaskedField, MaskedFlag));
        using var context = CreateCallContext();
        var response = await _sut.DescribeLayer(new Proto.DescribeLayerRequest
        {
            ServiceId = "test",
            LayerId = 0
        }, context);

        response.Layer.Fields.Select(field => field.Definition.Name).Should().Equal("name");
        response.Layer.ObjectIdField.Should().BeEmpty();
        AssertNoRead();
    }
}
