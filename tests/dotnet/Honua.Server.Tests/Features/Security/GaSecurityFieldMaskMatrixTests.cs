// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

// Cross-protocol GA security matrix complementing MaskedFieldDisclosureTests, MaskedFieldCalculateTests,
// MaskedFieldWordingTests, CrossProtocolPermissionMatrixTests, ApiKeyTokenParameterTests, and
// TenantDenialContractMatrixTests. Covers the remaining GA protocol surfaces (FeatureServer analytics,
// temporalExtent, queryTopFeatures, WMS, WFS, OGC API Features/Tiles, OData, STAC, gRPC, MCP, Export)
// under one shared PostGIS WebAppFixture.
[Collection("Database")]
public sealed partial class GaSecurityFieldMaskMatrixTests(GaSecurityFieldMaskMatrixFixture fixture)
    : IClassFixture<GaSecurityFieldMaskMatrixFixture>
{
    private const string Service = $"/rest/services/{WebAppFixture.TestServiceId}";
    private const string AdminKeyHeader = "X-API-Key";
    private const string MaskedDisplayField = GaSecurityFieldMaskMatrixFixture.MaskedDisplayField;
    private const string MaskedStatsField = GaSecurityFieldMaskMatrixFixture.MaskedStatsField;
    private const string MaskedTemporalField = GaSecurityFieldMaskMatrixFixture.MaskedTemporalField;
    private const string MaskedValue = GaSecurityFieldMaskMatrixFixture.MaskedValue;
    private const string MaskedYear = GaSecurityFieldMaskMatrixFixture.MaskedYear;
    private const string UnknownField = MaskedFieldResponses.UnknownField;

    private readonly WebAppFixture _app = fixture.App;

    // ---- 1. Masked field omitted from data, schema/listings, stats, temporal, and export ----

    [IntegrationTheory]
    [Protocol(
        TestProtocols.FeatureServer,
        TestProtocols.OgcApiFeatures,
        TestProtocols.OgcApiTiles,
        TestProtocols.ODataV4,
        TestProtocols.Stac,
        TestProtocols.Wms13)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}")]
    [Endpoint("GET /odata/$metadata")]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [InlineData("FeatureServer/temporalExtent", $"{Service}/FeatureServer/0/temporalExtent?f=json", HttpStatusCode.NotFound)]
    [InlineData("OGC-Features/items", "/ogc/features/collections/0/items?f=json", HttpStatusCode.OK)]
    [InlineData("OGC-Tiles/collection", "/ogc/tiles/collections/0?f=json", HttpStatusCode.OK)]
    [InlineData("OData/metadata", "/odata/$metadata", HttpStatusCode.OK)]
    [InlineData("OData/features", "/odata/Features(0)", HttpStatusCode.OK)]
    [InlineData("STAC/items", "/stac/collections/0/items", HttpStatusCode.OK)]
    [InlineData("WMS/capabilities", $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities", HttpStatusCode.OK)]
    [InlineData("WMS/getFeatureInfo-json",
        $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetFeatureInfo"
        + $"&LAYERS={WebAppFixture.TestOgcLayerName}&QUERY_LAYERS={WebAppFixture.TestOgcLayerName}"
        + "&CRS=CRS:84&BBOX=-123,37,-122,38&WIDTH=400&HEIGHT=400&I=200&J=200&INFO_FORMAT=application/json",
        HttpStatusCode.OK)]
    public async Task MaskedField_HttpSurface_NeverAppearsInPayload(
        string surface,
        string path,
        HttpStatusCode expectedStatus)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(AdminKeyHeader, fixture.ReaderKey);
        if (surface == "OData/metadata")
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        }

        using var response = await _app.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        if (surface == "FeatureServer/temporalExtent")
        {
            GeoServicesErrorAssertions.AssertGeoServicesError((int)response.StatusCode, body, [(int)expectedStatus]);
        }
        else
        {
            response.StatusCode.Should().Be(expectedStatus, "{0} body: {1}", surface, body);
        }
        body.Should().NotContain(MaskedDisplayField, "{0} must not disclose masked display field", surface);
        body.Should().NotContain(MaskedStatsField, "{0} must not disclose masked stats field", surface);
        body.Should().NotContain(MaskedTemporalField, "{0} must not disclose masked temporal field", surface);
        body.Should().NotContain(MaskedValue, "{0} must not disclose masked value", surface);
        body.Should().NotContain(MaskedYear, "{0} must not disclose masked temporal value", surface);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeLayer")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task MaskedField_GrpcDescribeAndQuery_OmitsMaskedFields()
    {
        using var channel = CreateGrpcWebChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);

        var describe = await client.DescribeLayerAsync(new Proto.DescribeLayerRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = 0,
        });
        var fieldNames = describe.Layer.Fields.Select(static f => f.Definition.Name).ToArray();
        fieldNames.Should().Contain("name").And.NotContain(GaSecurityFieldMaskMatrixFixture.LayerMaskedFields);
        describe.Layer.DisplayField.Should().NotBe(MaskedDisplayField);

        var query = await client.QueryFeaturesAsync(new Proto.QueryFeaturesRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = 0,
            Where = "1=1",
        });
        query.Features.Should().NotBeEmpty();
        foreach (var feature in query.Features)
        {
            feature.Attributes.Keys.Should().NotContain(GaSecurityFieldMaskMatrixFixture.LayerMaskedFields);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task MaskedField_McpDescribeAndQuery_OmitsMaskedFields()
    {
        var describe = await InvokeMcpToolAsync(
            new DescribeLayerTool(NullLogger<DescribeLayerTool>.Instance),
            $$"""{"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":0}""");
        describe.IsError.Should().BeFalse(describe.StructuredContent?.ToString());
        var describeJson = describe.StructuredContent!.Value.GetRawText();
        describeJson.Should().Contain("\"name\"")
            .And.NotContain(MaskedDisplayField)
            .And.NotContain(MaskedStatsField)
            .And.NotContain(MaskedTemporalField);

        var query = await InvokeMcpToolAsync(
            new QueryFeaturesTool(NullLogger<QueryFeaturesTool>.Instance),
            $$"""{"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":0,"outFields":["*"]}""");
        query.IsError.Should().BeFalse(query.StructuredContent?.ToString());
        var queryJson = query.StructuredContent!.Value.GetRawText();
        queryJson.Should().Contain("masked-probe")
            .And.NotContain(MaskedDisplayField)
            .And.NotContain(MaskedStatsField)
            .And.NotContain(MaskedTemporalField)
            .And.NotContain(MaskedValue)
            .And.NotContain(MaskedYear);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task MaskedField_AdminCsvExport_OmitsMaskedFields()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/layers/0/export?format=csv");
        request.Headers.Add(AdminKeyHeader, WebAppFixture.SharedAdminPassword);

        using var response = await _app.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("masked-probe")
            .And.NotContain(MaskedDisplayField)
            .And.NotContain(MaskedStatsField)
            .And.NotContain(MaskedTemporalField)
            .And.NotContain(MaskedValue)
            .And.NotContain(MaskedYear);
    }

    // ---- 2. Masked field error wording matches unknown field across GA analytics / query / MCP / gRPC ----

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryBins")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryDateBins")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryTopFeatures")]
    [InlineData(
        $"{Service}/FeatureServer/0/queryBins?bin=%7B%22fixedIntervalBin%22%3A%7B%22field%22%3A%22{{field}}%22%2C%22intervalSize%22%3A10%7D%7D&f=json",
        MaskedStatsField)]
    [InlineData(
        $"{Service}/FeatureServer/0/queryBins?bin=%7B%22fixedIntervalBin%22%3A%7B%22field%22%3A%22population%22%2C%22intervalSize%22%3A10%7D%7D"
        + "&outStatistics=%5B%7B%22statisticType%22%3A%22sum%22%2C%22onStatisticField%22%3A%22{field}%22%2C%22outStatisticFieldName%22%3A%22s%22%7D%5D&f=json",
        MaskedStatsField)]
    [InlineData(
        $"{Service}/FeatureServer/0/queryBins?bin=%7B%22fixedIntervalBin%22%3A%7B%22field%22%3A%22population%22%2C%22intervalSize%22%3A10%7D%7D&where={{field}}%20IS%20NULL&f=json",
        MaskedDisplayField)]
    [InlineData(
        $"{Service}/FeatureServer/0/queryDateBins?binField={{field}}&bin=%7B%22calendarBin%22%3A%7B%22unit%22%3A%22year%22%7D%7D&f=json",
        MaskedTemporalField)]
    [InlineData(
        $"{Service}/FeatureServer/0/queryDateBins?binField=event_date&bin=%7B%22calendarBin%22%3A%7B%22unit%22%3A%22year%22%7D%7D&where={{field}}%20IS%20NULL&f=json",
        MaskedDisplayField)]
    [InlineData(
        $"{Service}/FeatureServer/0/queryTopFeatures?topFilter=%7B%22groupByFields%22%3A%22{{field}}%22%2C%22topCount%22%3A1%2C%22orderByFields%22%3A%22name%20ASC%22%7D&f=json",
        MaskedDisplayField)]
    [InlineData(
        $"{Service}/FeatureServer/0/queryTopFeatures?topFilter=%7B%22groupByFields%22%3A%22name%22%2C%22topCount%22%3A1%2C%22orderByFields%22%3A%22name%20ASC%22%7D&where={{field}}%20IS%20NULL&f=json",
        MaskedDisplayField)]
    public async Task MaskedField_FeatureServerAnalytics_ReadsAsUnknownField(string template, string maskedField)
    {
        var unknown = await MaskedFieldResponses.ShouldReadAsUnknownAsync(
            async url =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add(AdminKeyHeader, fixture.ReaderKey);
                using var response = await _app.Client.SendAsync(request);
                return await response.Content.ReadAsStringAsync();
            },
            new(template, maskedField));

        unknown.Should().Contain(UnknownField, "the request must reach field validation");
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.Mcp)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [InlineData($$"""{"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":0,"outFields":["{field}"]}""")]
    [InlineData($$"""{"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":0,"where":"{field} IS NULL"}""")]
    public async Task MaskedField_McpQueryFeatures_ReadsAsUnknownField(string argumentsTemplate)
    {
        var masked = await InvokeMcpToolErrorAsync(argumentsTemplate.Replace("{field}", MaskedDisplayField, StringComparison.Ordinal));
        var unknown = await InvokeMcpToolErrorAsync(argumentsTemplate.Replace("{field}", UnknownField, StringComparison.Ordinal));

        unknown.Should().Contain(UnknownField);
        masked.Replace(MaskedDisplayField, UnknownField, StringComparison.Ordinal).Should().Be(unknown);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    [InlineData("where")]
    [InlineData("orderBy")]
    public async Task MaskedField_GrpcQueryFeatures_ReadsAsUnknownField(string parameter)
    {
        using var channel = CreateGrpcWebChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);

        async Task<RpcException> CallAsync(string field)
        {
            var request = new Proto.QueryFeaturesRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = 0,
                Where = parameter == "where" ? $"{field} IS NULL" : "1=1",
                OrderBy = parameter == "orderBy" ? field : string.Empty,
            };
            return (await FluentActions.Awaiting(() => client.QueryFeaturesAsync(request).ResponseAsync)
                .Should().ThrowAsync<RpcException>()).Which;
        }

        var masked = await CallAsync(MaskedDisplayField);
        var unknown = await CallAsync(UnknownField);

        masked.StatusCode.Should().Be(unknown.StatusCode).And.Be(StatusCode.InvalidArgument);
        if (parameter == "where")
        {
            // gRPC pre-validates where expressions via FeatureQuerySecurity (locked by GrpcMaskedFieldPredicateTests),
            // which emits UnknownFilterFieldException rather than filter-translator wording.
            masked.Status.Detail.Should().Be(Honua.Core.Exceptions.UnknownFilterFieldException.ForProperty(MaskedDisplayField).Message);
        }
        else
        {
            masked.Status.Detail.Replace(MaskedDisplayField, UnknownField, StringComparison.Ordinal)
                .Should().Be(unknown.Status.Detail);
        }
    }

    private GrpcChannel CreateGrpcWebChannel()
    {
        var handler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, _app.CreateHandler());
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });
    }

    private async Task<Honua.Ai.Protocols.Mcp.Models.McpToolsCallResult> InvokeMcpToolAsync(
        Honua.Ai.Protocols.Mcp.Tools.IMcpTool tool,
        string argumentsJson)
    {
        using var scope = _app.Services.CreateScope();
        var identity = new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "matrix-mcp-reader"),
                new System.Security.Claims.Claim("permission", $"read:{WebAppFixture.TestServiceId}"),
            ],
            "ApiKey");
        var httpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new System.Security.Claims.ClaimsPrincipal(identity),
        };
        using var doc = JsonDocument.Parse(argumentsJson);
        return await tool.InvokeAsync(httpContext, doc.RootElement.Clone(), CancellationToken.None);
    }

    private async Task<string> InvokeMcpToolErrorAsync(string argumentsJson)
    {
        try
        {
            _ = await InvokeMcpToolAsync(new QueryFeaturesTool(NullLogger<QueryFeaturesTool>.Instance), argumentsJson);
            throw new InvalidOperationException($"Expected validation failure for arguments: {argumentsJson}");
        }
        catch (Honua.Geoprocessing.GeoprocessingValidationException ex)
        {
            return ex.Message;
        }
    }
}
