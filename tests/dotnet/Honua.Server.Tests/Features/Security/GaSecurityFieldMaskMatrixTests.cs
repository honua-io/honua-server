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
public sealed class GaSecurityFieldMaskMatrixTests(GaSecurityFieldMaskMatrixFixture fixture)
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

    // ---- 3. Refused layer (objectid masked) omitted from listings and denied on direct access ----

    [IntegrationTheory]
    [Protocol(
        TestProtocols.FeatureServer,
        TestProtocols.MapServer,
        TestProtocols.OgcApiFeatures,
        TestProtocols.OgcApiTiles,
        TestProtocols.ODataV4,
        TestProtocols.Stac,
        TestProtocols.Wfs20,
        TestProtocols.Wms13)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer")]
    [Endpoint("GET /ogc/features/collections")]
    [Endpoint("GET /ogc/tiles/collections")]
    [Endpoint("GET /odata/$metadata")]
    [Endpoint("GET /stac/collections")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    [InlineData("FeatureServer", $"{Service}/FeatureServer?f=json", $"{Service}/FeatureServer/1?f=json")]
    [InlineData("MapServer", $"{Service}/MapServer?f=json", $"{Service}/MapServer/1?f=json")]
    [InlineData("OGC-Features", "/ogc/features/collections?f=json", "/ogc/features/collections/1?f=json")]
    [InlineData("OGC-Tiles", "/ogc/tiles/collections?f=json", "/ogc/tiles/collections/1?f=json")]
    [InlineData("OData", "/odata/$metadata", "/odata/Features(1)")]
    [InlineData("STAC", "/stac/collections", "/stac/collections/1")]
    [InlineData("WFS", "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetCapabilities", "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=test:Related_Test_Layer_1")]
    [InlineData("WMS", $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities", null)]
    public async Task RefusedLayer_HttpListingOmitsLayer_AndDirectAccessIsDenied(
        string surface,
        string listingPath,
        string? directPath)
    {
        fixture.Masks.RefuseRelatedLayer = true;
        try
        {
            using var listingRequest = new HttpRequestMessage(HttpMethod.Get, listingPath);
            listingRequest.Headers.Add(AdminKeyHeader, fixture.ReaderKey);
            if (surface == "OData")
            {
                listingRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
            }

            using var listingResponse = await _app.Client.SendAsync(listingRequest);
            var listingBody = await listingResponse.Content.ReadAsStringAsync();

            listingResponse.StatusCode.Should().Be(HttpStatusCode.OK, "{0} listing: {1}", surface, listingBody);
            listingBody.Should().NotContain(GaSecurityFieldMaskMatrixFixture.RelatedLayer1Name,
                "{0} listing must omit refused layer", surface);
            listingBody.Should().NotContain("related_test_layer_1",
                "{0} listing must omit refused layer identifier", surface);

            if (directPath is null)
            {
                return;
            }

            using var directRequest = new HttpRequestMessage(HttpMethod.Get, directPath);
            directRequest.Headers.Add(AdminKeyHeader, fixture.ReaderKey);
            using var directResponse = await _app.Client.SendAsync(directRequest);
            var directBody = await directResponse.Content.ReadAsStringAsync();
            if (surface is "FeatureServer" or "MapServer")
            {
                GeoServicesErrorAssertions.AssertGeoServicesError((int)directResponse.StatusCode, directBody, [403]);
            }
            else
            {
                directResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
                    "{0} direct access to refused layer: {1}", surface, directBody);
            }
        }
        finally
        {
            fixture.Masks.RefuseRelatedLayer = false;
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.GetMetadata)]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeService")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeLayer")]
    public async Task RefusedLayer_GrpcDescribeServiceOmitsLayer_AndOriginOmitsRelationship()
    {
        fixture.Masks.RefuseRelatedLayer = true;
        try
        {
            using var channel = CreateGrpcWebChannel();
            var client = new Proto.FeatureService.FeatureServiceClient(channel);

            var service = await client.DescribeServiceAsync(new Proto.DescribeServiceRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
            });
            service.Layers.Select(static l => l.LayerId).Should().Contain(0).And.NotContain(1);

            var origin = await client.DescribeLayerAsync(new Proto.DescribeLayerRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = 0,
            });
            origin.Layer.Relationships.Select(static r => r.RelatedLayerId).Should().NotContain(1);

            var act = async () => await client.DescribeLayerAsync(new Proto.DescribeLayerRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = 1,
            });
            (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        }
        finally
        {
            fixture.Masks.RefuseRelatedLayer = false;
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RefusedLayer_McpListLayersOmitsLayer_AndDescribeRefusesWithoutRowCount()
    {
        fixture.Masks.RefuseRelatedLayer = true;
        try
        {
            var list = await InvokeMcpToolAsync(
                new ListLayersTool(NullLogger<ListLayersTool>.Instance),
                """{}""");
            list.IsError.Should().BeFalse();
            list.StructuredContent!.Value.GetRawText()
                .Should().NotContain(GaSecurityFieldMaskMatrixFixture.RelatedLayer1Name);

            var describeAct = () => InvokeMcpToolAsync(
                new DescribeLayerTool(NullLogger<DescribeLayerTool>.Instance),
                $$"""{"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":1,"includeRowCount":true}""");
            await describeAct.Should().ThrowAsync<Honua.Core.Exceptions.ResourceAccessDeniedException>();
        }
        finally
        {
            fixture.Masks.RefuseRelatedLayer = false;
        }
    }

    // ---- 4. Scoped read-only API key denied on mutations/admin & invalid/query-string admin key denied ----

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Admin)]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /api/v1/admin/api-keys")]
    [InlineData("POST", $"{Service}/FeatureServer/0/applyEdits", "adds=%5B%7B%22attributes%22%3A%7B%22name%22%3A%22x%22%7D%7D%5D&f=json", "application/x-www-form-urlencoded")]
    [InlineData("POST", "/ogc/features/collections/0/items", """{"type":"Feature","properties":{"name":"x"},"geometry":{"type":"Point","coordinates":[-122.5,37.5]}}""", "application/geo+json")]
    [InlineData("GET", "/api/v1/admin/api-keys", null, null)]
    public async Task ScopedReadOnlyApiKey_DeniedOnMutationsAndAdmin(
        string method,
        string path,
        string? body,
        string? contentType)
    {
        var store = _app.Services.GetRequiredService<IAdminApiKeyStore>();
        var readOnly = await store.CreateAsync(
            $"ro-matrix-{Guid.NewGuid():N}",
            [$"read:{WebAppFixture.TestServiceId}"],
            DateTimeOffset.UtcNow.AddMinutes(5),
            "test",
            CancellationToken.None);

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add(AdminKeyHeader, readOnly.Key);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, contentType!);
        }

        using var response = await _app.Client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();

        if (path.Contains("/FeatureServer/", StringComparison.Ordinal))
        {
            GeoServicesErrorAssertions.AssertGeoServicesError((int)response.StatusCode, responseBody, [401, 403]);
        }
        else
        {
            new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden }
                .Should().Contain(response.StatusCode, "{0} {1}: {2}", method, path, responseBody);
        }
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/admin/api-keys")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    [InlineData("/api/v1/admin/api-keys", null, "invalid-key")]
    [InlineData($"/api/v1/admin/services/{WebAppFixture.TestServiceId}/layers/0/export?format=csv", null, "invalid-key")]
    [InlineData("/api/v1/admin/api-keys?api_key=" + WebAppFixture.SharedAdminPassword, null, null)]
    [InlineData("/api/v1/admin/api-keys?token=" + WebAppFixture.SharedAdminPassword, null, null)]
    [InlineData($"/api/v1/admin/services/{WebAppFixture.TestServiceId}/layers/0/export?format=csv&api_key=" + WebAppFixture.SharedAdminPassword, null, null)]
    public async Task InvalidOrQueryStringAdminKey_IsDenied(string path, string? unused, string? headerKey)
    {
        _ = unused;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (headerKey is not null)
        {
            request.Headers.Add(AdminKeyHeader, headerKey);
        }

        using var response = await _app.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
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

public sealed class GaSecurityFieldMaskMatrixFixture : IAsyncLifetime
{
    public const string MaskedDisplayField = "notes";
    public const string MaskedStatsField = "founded_year";
    public const string MaskedTemporalField = "timestamp";
    public const string RelatedLayer1Name = "Related Test Layer 1";
    public const string MaskedValue = "withheld-matrix-note";
    public const string MaskedYear = "1998";
    public static readonly string[] LayerMaskedFields = [MaskedDisplayField, MaskedTemporalField, MaskedStatsField];

    public MatrixFieldMasks Masks { get; } = new();

    public string ReaderKey { get; private set; } = string.Empty;

    public WebAppFixture App { get; }

    public GaSecurityFieldMaskMatrixFixture()
        => App = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ReplaceService<IFieldMaskSource>(Masks);

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        var keyStore = App.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await keyStore.CreateAsync(
            $"ga-matrix-reader-{Guid.NewGuid():N}",
            [$"read:{WebAppFixture.TestServiceId}"],
            DateTimeOffset.UtcNow.AddMinutes(30),
            "test",
            CancellationToken.None);
        ReaderKey = created.Key;
        await App.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            Display = (resource.Display ?? new MetadataV2ObjectDisplay()) with { DisplayField = MaskedDisplayField },
        });
        var origin = await InsertAsync(WebAppFixture.TestLayerId, $$"""
            {"name":"masked-probe","notes":"{{MaskedValue}}","timestamp":"{{MaskedYear}}-06-01T00:00:00Z","founded_year":1850,"population":100}
            """);
        await InsertAsync(1, $$"""{"name":"related-1-probe","related_id":{{origin}}}""");
        await InsertAsync(2, $$"""{"name":"related-2-probe","type":"withheld-type","secondary_id":{{origin}}}""");
    }

    public Task DisposeAsync() => App.DisposeAsync();

    private async Task<long> InsertAsync(int layerId, string attributes)
    {
        var schema = App.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await App.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326), @attributes::jsonb)
            RETURNING objectid;
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("attributes", attributes);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public sealed class MatrixFieldMasks : IFieldMaskSource
    {
        public bool RefuseRelatedLayer { get; set; }

        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
        {
            if (RefuseRelatedLayer && string.Equals(resource.Metadata.Name, RelatedLayer1Name, StringComparison.Ordinal))
            {
                throw new Honua.Core.Exceptions.ResourceAccessDeniedException();
            }

            return Task.FromResult(resource.Metadata.Name switch
            {
                "Test Layer" => [.. LayerMaskedFields],
                "Secondary Related Layer" => ImmutableArray.Create("type"),
                _ => ImmutableArray<string>.Empty,
            });
        }
    }
}
