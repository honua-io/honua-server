// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcIntegrationTests
{
    [IntegrationTheory]
    [InlineData("")]
    [InlineData(" ")]
    [Operation(Operations.ContractTesting)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeService")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeService")]
    public async Task DescribeService_WithoutServiceId_ReturnsInvalidArgument(string serviceId)
    {
        var call = async () => await _client!.DescribeServiceAsync(new Proto.DescribeServiceRequest
        {
            ServiceId = serviceId
        }, _headers);

        (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [IntegrationTheory]
    [InlineData("")]
    [InlineData(" ")]
    [Operation(Operations.ContractTesting)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeLayer")]
    public async Task DescribeLayer_WithoutServiceId_ReturnsInvalidArgument(string serviceId)
    {
        var call = async () => await _client!.DescribeLayerAsync(new Proto.DescribeLayerRequest
        {
            ServiceId = serviceId,
            LayerId = WebAppFixture.TestLayerId
        }, _headers);

        (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeLayer")]
    public async Task DescribeLayer_ReturnsNativeSchemaWithoutFeatureRows()
    {
        var response = await _client!.DescribeLayerAsync(new Proto.DescribeLayerRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = WebAppFixture.TestLayerId
        }, _headers);

        response.Layer.ServiceId.Should().Be(WebAppFixture.TestServiceId);
        response.Layer.LayerId.Should().Be(WebAppFixture.TestLayerId);
        response.Layer.ObjectIdField.Should().Be("objectid");
        response.Layer.Fields.Select(field => field.Definition.Name)
            .Should().Contain(["objectid", "name", "category"]);
        response.Layer.Capabilities.Query.Should().BeTrue();
        response.Layer.Capabilities.QueryStream.Should().BeTrue();
        response.Layer.Capabilities.ListAttachments.Should().BeTrue();
        response.Layer.Capabilities.UploadAttachments.Should().BeFalse();
        response.Layer.Capabilities.DeleteAttachments.Should().BeFalse();
        response.Layer.AttachmentLimits.Should().NotBeNull();
        response.Layer.AttachmentLimits.MaxFileBytes.Should().Be(5 * 1024 * 1024);
        response.Layer.AttachmentLimits.MaxUnaryUploadBytes.Should().Be(1024 * 1024);
        response.Layer.AttachmentLimits.MaxChunkBytes.Should().Be(1024 * 1024);
        response.Layer.MaxRecordCount.Should().BePositive();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeService")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeService")]
    public async Task DescribeService_ReturnsDiscoverableLayerAndRejectsInvalidPaging()
    {
        var response = await _client!.DescribeServiceAsync(new Proto.DescribeServiceRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            PageSize = 1
        }, _headers);

        response.Service.ServiceId.Should().Be(WebAppFixture.TestServiceId);
        response.Layers.Should().ContainSingle();
        response.Service.Capabilities.Query.Should().BeTrue();
        response.Service.Capabilities.ListAttachments.Should().BeTrue();
        var invalid = async () => await _client!.DescribeServiceAsync(new Proto.DescribeServiceRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            PageSize = -1
        }, _headers);
        (await invalid.Should().ThrowAsync<RpcException>()).Which.StatusCode
            .Should().Be(StatusCode.InvalidArgument);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeLayer")]
    public async Task DescribeLayer_MissingLayer_ReturnsNotFound()
    {
        var call = async () => await _client!.DescribeLayerAsync(new Proto.DescribeLayerRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = int.MaxValue
        }, _headers);

        (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);
    }

    [IntegrationTheory]
    [InlineData("not-a-token")]
    [InlineData("other-service\n0\n1")]
    [InlineData("test\n0\n-1")]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeService")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeService")]
    public async Task DescribeService_RejectsMalformedOrForeignPageTokens(string payload)
    {
        var call = async () => await _client!.DescribeServiceAsync(new Proto.DescribeServiceRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            PageToken = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
        }, _headers);

        (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_OverMaxRecordCount_ClampsAndReportsAppliedLimitOnBothGrpcAndRest()
    {
        var layer = await _client!.DescribeLayerAsync(new Proto.DescribeLayerRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = WebAppFixture.TestLayerId
        }, _headers);
        var maxRecordCount = layer.Layer.MaxRecordCount;
        var overLimit = maxRecordCount + 1;
        var expectedLimit = maxRecordCount.ToString(CultureInfo.InvariantCulture);

        var grpcCall = _client.QueryFeaturesAsync(new Proto.QueryFeaturesRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = WebAppFixture.TestLayerId,
            Where = "1=1",
            ResultRecordCountLong = overLimit
        }, _headers);
        var grpcResponse = await grpcCall.ResponseAsync;
        var grpcAppliedLimit = grpcCall.GetTrailers().GetValue(HonuaFeatureService.AppliedLimitTrailer);

        using var httpClient = _fixture.CreateClient();
        using var restResponse = await httpClient.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query"
            + $"?where=1%3D1&f=json&resultRecordCount={overLimit}");
        restResponse.EnsureSuccessStatusCode();
        using var restDoc = JsonDocument.Parse(await restResponse.Content.ReadAsStringAsync());

        grpcResponse.Features.Should().HaveCount((int)SeededFeatureCount);
        restDoc.RootElement.GetProperty("features").GetArrayLength().Should().Be((int)SeededFeatureCount);
        grpcResponse.ExceededTransferLimit.Should().Be(
            restDoc.RootElement.GetProperty("exceededTransferLimit").GetBoolean());
        grpcAppliedLimit.Should().Be(expectedLimit);
        restResponse.Headers.TryGetValues("Honua-Applied-Limit", out var restValues).Should().BeTrue();
        restValues.Should().ContainSingle().Which.Should().Be(expectedLimit);
    }
}
