// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Protocol(TestProtocols.Grpc)]
[Operation(Operations.Query)]
public sealed class GrpcWave3Tests
{
    private const string GlobalIdField = "globalid";

    [UnitTest]
    public void PackedOrdinates_ExceedingMaxVertices_ThrowsInvalidArgument()
    {
        var sequence = new Proto.CoordinateSequence { Stride = 2 };
        sequence.Ordinates.AddRange(Enumerable.Range(0, 12).Select(static i => (double)i));

        var act = () => GrpcPackedOrdinates.Decode(sequence, maxVertices: 5);

        act.Should().Throw<RpcException>()
            .Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [UnitTest]
    public void ToFeatureQuery_PackedSpatialFilterExceedingMaxVertices_ThrowsInvalidArgument()
    {
        var ring = new Proto.CoordinateSequence { Stride = 2 };
        ring.Ordinates.AddRange(new double[] { 0, 0, 1, 0, 1, 1, 0, 1, 0, 0 });
        var polygon = new Proto.PolygonGeometry();
        polygon.Rings.Add(ring);
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            SpatialFilter = new Proto.SpatialFilter
            {
                Geometry = new Proto.Geometry { Polygon = polygon },
                SpatialRelationship = Proto.SpatialRelationship.Intersects
            }
        };

        var limits = new GeometryLimits { MaxVerticesPerGeometry = 4 };
        var act = () => GrpcConversionHelpers.ToFeatureQuery(request, limits);

        act.Should().Throw<RpcException>()
            .Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [UnitTest]
    public void ToFeatureQuery_MultiPartSpatialFilterExceedingCumulativeVertexBudget_ThrowsInvalidArgument()
    {
        var polyline = new Proto.PolylineGeometry();
        for (var i = 0; i < 3; i++)
        {
            var path = new Proto.CoordinateSequence { Stride = 2 };
            path.Ordinates.AddRange(new double[] { i, 0, i + 1, 1 });
            polyline.Paths.Add(path);
        }

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            SpatialFilter = new Proto.SpatialFilter
            {
                Geometry = new Proto.Geometry { Polyline = polyline },
                SpatialRelationship = Proto.SpatialRelationship.Intersects
            }
        };

        var limits = new GeometryLimits { MaxVerticesPerGeometry = 5 };
        var act = () => GrpcConversionHelpers.ToFeatureQuery(request, limits);

        act.Should().Throw<RpcException>()
            .Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [UnitTest]
    public void ToFeatureQuery_SpatialFilterExceedingMaxGeometrySize_ThrowsInvalidArgument()
    {
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            SpatialFilter = new Proto.SpatialFilter
            {
                Geometry = new Proto.Geometry { Point = new Proto.PointGeometry { X = 1.0, Y = 2.0 } },
                SpatialRelationship = Proto.SpatialRelationship.Intersects
            }
        };

        var limits = new GeometryLimits { MaxGeometrySize = 4 };
        var act = () => GrpcConversionHelpers.ToFeatureQuery(request, limits);

        act.Should().Throw<RpcException>()
            .Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [UnitTest]
    public async Task QueryFeatures_ObjectIdsExceedingLimitWithResultRecordCountOne_ThrowsInvalidArgument()
    {
        var limits = new LimitsOptions { Query = new QueryLimits { MaxRecordCount = 100 } };
        using var receipts = new GrpcApplyEditsReceipts();
        var (sut, _, _) = CreateServiceUnderTest(limits, receipts);
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ResultRecordCountLong = 1
        };
        request.ObjectIds.AddRange(Enumerable.Range(1, 101).Select(static i => (long)i));

        using var context = GrpcFeatureServiceTests.CreateCallContext(GrpcFeatureServiceTests.CreateAuthenticatedUser("admin"));
        var act = async () => await sut.QueryFeatures(request, context);

        (await act.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [UnitTest]
    public async Task QueryFeaturesStream_ObjectIdsExceedingLimitWithResultRecordCountOne_ThrowsInvalidArgument()
    {
        var limits = new LimitsOptions { Query = new QueryLimits { MaxRecordCount = 100 } };
        using var receipts = new GrpcApplyEditsReceipts();
        var (sut, _, _) = CreateServiceUnderTest(limits, receipts);
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ResultRecordCountLong = 1
        };
        request.ObjectIds.AddRange(Enumerable.Range(1, 101).Select(static i => (long)i));

        using var context = GrpcFeatureServiceTests.CreateCallContext(GrpcFeatureServiceTests.CreateAuthenticatedUser("admin"));
        var act = async () => await sut.QueryFeaturesStream(request, new NoOpStreamWriter<Proto.FeaturePage>(), context);

        (await act.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [UnitTest]
    public async Task QueryFeatures_AndStream_PayloadExceedingMaxReadOnlyPayloadSize_ThrowsResourceExhausted()
    {
        var limits = new LimitsOptions { Query = new QueryLimits { MaxReadOnlyPayloadSize = 64 } };
        using var receipts = new GrpcApplyEditsReceipts();
        var (sut, _, _) = CreateServiceUnderTest(limits, receipts);
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = new string('a', 128)
        };

        using var context = GrpcFeatureServiceTests.CreateCallContext(GrpcFeatureServiceTests.CreateAuthenticatedUser("admin"));
        var unaryAct = async () => await sut.QueryFeatures(request, context);
        var streamAct = async () => await sut.QueryFeaturesStream(request, new NoOpStreamWriter<Proto.FeaturePage>(), context);

        (await unaryAct.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.ResourceExhausted);
        (await streamAct.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.ResourceExhausted);
    }

    [UnitTest]
    public async Task QueryFeatures_WithWhereAndGlobalIds_SetsSqlFilterSupplementsWhereTrue()
    {
        using var receipts = new GrpcApplyEditsReceipts();
        var (sut, reader, _) = CreateServiceUnderTest(new LimitsOptions(), receipts);
        FeatureQuery? captured = null;
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                captured = callInfo.ArgAt<FeatureQuery>(1);
                return Task.FromResult(QueryResult<Feature>.Create(0, []));
            });

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = "name = 'park'"
        };
        request.GlobalIds.Add(Guid.NewGuid().ToString("D"));

        using var context = GrpcFeatureServiceTests.CreateCallContext(GrpcFeatureServiceTests.CreateAuthenticatedUser("admin"));
        await sut.QueryFeatures(request, context);

        captured.Should().NotBeNull();
        var query = captured!.Value;
        query.SqlFilterSupplementsWhere.Should().BeTrue();
        query.SqlFilter.Should().NotBeNull();
    }

    [UnitTest]
    public async Task QueryFeatures_WithWhereOnly_LeavesSqlFilterSupplementsWhereFalse()
    {
        using var receipts = new GrpcApplyEditsReceipts();
        var (sut, reader, _) = CreateServiceUnderTest(new LimitsOptions(), receipts);
        FeatureQuery? captured = null;
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                captured = callInfo.ArgAt<FeatureQuery>(1);
                return Task.FromResult(QueryResult<Feature>.Create(0, []));
            });

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = "name = 'park'"
        };

        using var context = GrpcFeatureServiceTests.CreateCallContext(GrpcFeatureServiceTests.CreateAuthenticatedUser("admin"));
        await sut.QueryFeatures(request, context);

        captured.Should().NotBeNull();
        captured!.Value.SqlFilterSupplementsWhere.Should().BeFalse();
    }

    [UnitTest]
    public void DeclareRequestKinds_MarksReadRpcsReadOnlyAndWriteRpcsHandlerAuthorized()
    {
        var conventions = new List<Action<EndpointBuilder>>();
        var builder = new CapturingEndpointConventionBuilder(conventions);

        HonuaFeatureService.DeclareRequestKinds(builder);

        var queryEndpoint = BuildEndpoint("/geospatial.v1.FeatureService/QueryFeatures", conventions);
        var streamEndpoint = BuildEndpoint("/geospatial.v1.FeatureService/QueryFeaturesStream", conventions);
        var applyEditsEndpoint = BuildEndpoint("/geospatial.v1.FeatureService/ApplyEdits", conventions);
        var serviceEditsEndpoint = BuildEndpoint("/geospatial.v1.FeatureService/ApplyServiceEdits", conventions);
        var uploadEndpoint = BuildEndpoint("/geospatial.v1.FeatureService/UploadAttachment", conventions);

        queryEndpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>().Should().BeSameAs(ReadOnlyRequestMetadata.Instance);
        streamEndpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>().Should().BeSameAs(ReadOnlyRequestMetadata.Instance);
        applyEditsEndpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>().Should().BeNull();
        serviceEditsEndpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>().Should().BeNull();
        uploadEndpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>().Should().BeNull();
        queryEndpoint.Metadata.GetMetadata<HandlerAuthorizedEndpointMetadata>().Should().BeNull();
        serviceEditsEndpoint.Metadata.GetMetadata<HandlerAuthorizedEndpointMetadata>().Should().NotBeNull();
        uploadEndpoint.Metadata.GetMetadata<HandlerAuthorizedEndpointMetadata>().Should().NotBeNull();
    }

    private static (HonuaFeatureService Sut, IFeatureReader Reader, IResourceValidator Validator) CreateServiceUnderTest(
        LimitsOptions limits,
        GrpcApplyEditsReceipts receipts)
    {
        var validator = Substitute.For<IResourceValidator>();
        var reader = Substitute.For<IFeatureReader>();
        var writer = Substitute.For<IFeatureWriter>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        var crsDetection = Substitute.For<ICrsDetectionService>();
        var crsRegistry = Substitute.For<ICrsRegistry>();
#pragma warning disable CA2012
        crsRegistry.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<bool>(true));
#pragma warning restore CA2012

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-test", Name = "test" },
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = MetadataV2SpatialReference.Wgs84
            },
            Editing = new MetadataV2ObjectEditing { GlobalIdField = GlobalIdField },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = GlobalIdField, Type = MetadataV2FieldType.Uuid, Nullable = true }
            ]
        };
        var service = GrpcFeatureServiceTests.CreateService("test");
        var triple = GrpcFeatureServiceTests.CreateTriple(service, resource);
        validator.ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple));

        var sut = new HonuaFeatureService(
            validator,
            reader,
            writer,
            streamingStore,
            new CommonQueryValidator(Options.Create(limits)),
            new SpatialReferenceResolver(crsDetection, crsRegistry),
            new FeatureMutationEventService(
                Substitute.For<IFeatureChangeEventPublisher>(),
                outboxCapabilityProvider: Substitute.For<IOutboxCapabilityProvider>()),
            Options.Create(limits),
            Options.Create(new GrpcOptions()),
            NullLogger<HonuaFeatureService>.Instance,
            receipts);

        return (sut, reader, validator);
    }

    private static Endpoint BuildEndpoint(string route, IReadOnlyList<Action<EndpointBuilder>> conventions)
    {
        var endpointBuilder = new RouteEndpointBuilder(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse(route),
            order: 0);
        foreach (var convention in conventions)
        {
            convention(endpointBuilder);
        }

        return endpointBuilder.Build();
    }

    private sealed class CapturingEndpointConventionBuilder(List<Action<EndpointBuilder>> conventions) : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention) => conventions.Add(convention);
    }

    private sealed class NoOpStreamWriter<T> : IServerStreamWriter<T>
    {
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(T message) => Task.CompletedTask;
    }
}
