// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class GeoServicesRestClientSourceSdkTests
{
    private const string PointFeatures = """
        {
          "objectIdFieldName": "OBJECTID",
          "spatialReference": { "wkid": 102100, "latestWkid": 3857 },
          "exceededTransferLimit": true,
          "features": [
            { "attributes": { "OBJECTID": 17, "NAME": "Hydrant A", "PRESSURE": 61.5 }, "geometry": { "x": -157.81, "y": 21.3, "z": 12.25, "m": 3.5 } },
            { "attributes": { "OBJECTID": 18, "NAME": null, "PRESSURE": 58 }, "geometry": { "x": -157.82, "y": 21.31, "z": 13.5, "m": 4 } }
          ]
        }
        """;

    public static TheoryData<string, string> SourceRoots => new()
    {
        { "https://services.arcgis.com/Org123/arcgis/rest/services/Hydrants/FeatureServer", "/Org123/arcgis/rest/services/Hydrants/FeatureServer" },
        { "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", "/arcgis/rest/services/Inspections/FeatureServer" },
        { "https://gis.example.com/arcgis/rest/services/Utilities/Water/FeatureServer/", "/arcgis/rest/services/Utilities/Water/FeatureServer" },
        { "https://gis.example.com/arcgis/rest/services/Basemap/Parcels/MapServer", "/arcgis/rest/services/Basemap/Parcels/MapServer" },
    };

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(SourceRoots))]
    public async Task QueryFeaturesAsync_AddressesEverySourceRootShape_AndReturnsSourceValues(string serviceUrl, string expectedServicePath)
    {
        var handler = new ScriptedHandler(_ => Json(PointFeatures));
        var client = CreateClient(handler);

        var result = await client.QueryFeaturesAsync(
            serviceUrl, 3, offset: 40, batchSize: 2, whereClause: "STATUS = 'Active'", outFields: ["OBJECTID", "NAME", "PRESSURE"],
            outSrid: 4326, timeoutSeconds: 5, maxRetries: 0, CancellationToken.None);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.AbsolutePath.Should().Be(expectedServicePath + "/3/query");
        var query = ParseQuery(request.Uri);
        query.Should().Contain("where", "STATUS = 'Active'")
            .And.Contain("outFields", "OBJECTID,NAME,PRESSURE")
            .And.Contain("returnGeometry", "true")
            .And.Contain("returnZ", "true")
            .And.Contain("returnM", "true")
            .And.Contain("resultOffset", "40")
            .And.Contain("resultRecordCount", "2")
            .And.Contain("outSR", "4326")
            .And.Contain("f", "json")
            .And.NotContainKey("objectIds");

        result.ExceededTransferLimit.Should().BeTrue();
        result.SpatialReferenceWkid.Should().Be(102100);
        result.Features.Should().HaveCount(2);
        result.Features[0].Attributes!["OBJECTID"].GetInt64().Should().Be(17);
        result.Features[0].Attributes!["NAME"].GetString().Should().Be("Hydrant A");
        result.Features[0].Attributes!["PRESSURE"].GetDouble().Should().Be(61.5);
        result.Features[1].Attributes!["NAME"].ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        var geometry = result.Features[1].Geometry!.Value;
        geometry.GetProperty("x").GetDouble().Should().Be(-157.82);
        geometry.GetProperty("z").GetDouble().Should().Be(13.5);
        geometry.GetProperty("m").GetDouble().Should().Be(4);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(SourceRoots))]
    public async Task MetadataReads_UseEverySourceRoot_AndPreserveRawSourcePresence(string serviceUrl, string expectedServicePath)
    {
        const string metadata = """
            {"id":3,"name":"Inspection","type":"Feature Layer",
             "extent":{"xmin":1,"ymin":2,"xmax":3,"ymax":4,"spatialReference":{"wkt":"LOCAL_CS[\"Survey\"]","vendorFlag":true}},
             "fields":[{"name":"OMITTED","type":"esriFieldTypeString"},
                       {"name":"REQUIRED","type":"esriFieldTypeString","nullable":false,"editable":false},
                       {"name":"OPTIONAL","type":"esriFieldTypeString","nullable":true,"editable":true}],
             "vendorMetadata":{"largeId":9007199254740993,"explicitNull":null}}
            """;
        var handler = new ScriptedHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal)
            ? Json("""{"count":2}""")
            : Json(metadata));
        var client = CreateClient(handler);
        var credentials = TokenCredentials("metadata-secret");

        using var service = await client.GetServiceMetadataAsync(serviceUrl, 0, 5, credentials, CancellationToken.None);
        using var layer = await client.GetLayerMetadataAsync(serviceUrl, 3, 0, 5, credentials, CancellationToken.None);
        var typed = await client.GetLayerInfoAsync(serviceUrl, 3, 5, 0, CancellationToken.None, credentials);

        service.RootElement.GetRawText().Should().Be(metadata);
        layer.RootElement.GetRawText().Should().Be(metadata);
        layer.RootElement.TryGetProperty("hasAttachments", out _).Should().BeFalse();
        layer.RootElement.GetProperty("fields")[0].TryGetProperty("nullable", out _).Should().BeFalse();
        layer.RootElement.GetProperty("extent").GetProperty("spatialReference").TryGetProperty("wkid", out _).Should().BeFalse();
        layer.RootElement.GetProperty("vendorMetadata").GetProperty("largeId").GetInt64().Should().Be(9_007_199_254_740_993);
        typed.Fields.Select(static field => field.Nullable).Should().Equal(true, false, true);
        typed.SpatialReferenceWkid.Should().BeNull();
        typed.MaxRecordCount.Should().BeNull();
        typed.FeatureCount.Should().Be(2);
        handler.Requests.Select(static request => request.Uri.AbsolutePath).Should().Equal(
            expectedServicePath, expectedServicePath + "/3", expectedServicePath + "/3", expectedServicePath + "/3/query");
        handler.Requests.Should().OnlyContain(request => request.GeoServicesAuthorization == "Bearer metadata-secret"
            && !request.Uri.Query.Contains("metadata-secret", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task PublishedSdkMetadata_PreservesFieldPresenceCrsDomainsRelationshipsAndIds()
    {
        const string metadata = """
            {"id":3,"name":"Survey","type":"Feature Layer","hasZ":true,"hasM":true,
             "objectIdField":"OBJECTID","globalIdField":"GLOBALID","hasAttachments":true,
             "maxRecordCount":750,"minScale":50000,"maxScale":0,
             "advancedQueryCapabilities":{"supportsPagination":false},
             "extent":{"xmin":1,"ymin":2,"xmax":3,"ymax":4,
                       "spatialReference":{"wkt":"LOCAL_CS[\"Survey\"]","latestWkt":"LOCAL_CS[\"Survey latest\"]"}},
             "fields":[{"name":"OMITTED","type":"esriFieldTypeString"},
                       {"name":"REQUIRED","type":"esriFieldTypeString","nullable":false,"editable":false},
                       {"name":"OPTIONAL","type":"esriFieldTypeString","nullable":true,"editable":true,
                        "domain":{"type":"codedValue","name":"Status","codedValues":[{"name":"Active","code":9007199254740993}]}},
                       {"name":"NULL","type":"esriFieldTypeString","nullable":null,"editable":null}],
             "relationships":[{"id":7,"name":"Inspections","relatedTableId":9,
                               "role":"esriRelRoleOrigin","cardinality":"esriRelCardinalityOneToMany","keyField":"GLOBALID"}],
             "vendorMetadata":{"largeId":9007199254740993}}
            """;
        var handler = new ScriptedHandler(request => request.RequestUri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal)
            ? Json("""{"count":2}""") : Json(metadata));
        using var http = new HttpClient(handler);
        const string source = "https://gis.example.com/arcgis/rest/services/Survey/FeatureServer";
        ArcGisServiceRoot.TryParse(new Uri(source), out var root).Should().BeTrue();
        var sdk = new HonuaFeatureServerClient(http, root!.ToClientOptions());

        var layer = await sdk.GetLayerInfoAsync(root.ServiceId, 3);

        layer.Fields!.Select(static field => field.IsNullable).Should().Equal(null, false, true, null);
        layer.Fields!.Select(static field => field.IsEditable).Should().Equal(null, false, true, null);
        layer.Extent!.SpatialReference!.Wkt.Should().Be("LOCAL_CS[\"Survey\"]");
        layer.Extent.SpatialReference.LatestWkt.Should().Be("LOCAL_CS[\"Survey latest\"]");
        layer.Fields![2].Domain!.Value.GetProperty("codedValues")[0].GetProperty("code")
            .GetInt64().Should().Be(9_007_199_254_740_993);
        layer.Relationships!.Value[0].GetProperty("relatedTableId").GetInt32().Should().Be(9);
        layer.ObjectIdField.Should().Be("OBJECTID");
        layer.AdditionalProperties!["vendorMetadata"].GetProperty("largeId").GetInt64().Should().Be(9_007_199_254_740_993);

        var imported = await CreateClient(handler).GetLayerInfoAsync(source, 3, 5, 0, CancellationToken.None);
        imported.Id.Should().Be(3);
        imported.GlobalIdField.Should().Be("GLOBALID");
        imported.HasAttachments.Should().BeTrue();
        imported.HasZ.Should().BeTrue();
        imported.HasM.Should().BeTrue();
        imported.MaxRecordCount.Should().Be(750);
        imported.MinScale.Should().Be(50000);
        imported.MaxScale.Should().Be(0);
        imported.SupportsPagination.Should().BeFalse();
        imported.Fields.Select(static field => field.Nullable).Should().Equal(true, false, true, true);
        imported.Fields[2].Domain.Should().NotBeNull();
        imported.Fields[2].Domain!.CodedValues.Should().ContainSingle().Subject!.Code.GetInt64()
            .Should().Be(9_007_199_254_740_993);
        var relationship = imported.Relationships.Should().ContainSingle().Subject;
        relationship!.Id.Should().Be(7);
        relationship.RelatedTableId.Should().Be(9);
        relationship.KeyField.Should().Be("GLOBALID");
        imported.Extent!.Xmin.Should().Be(1);
        imported.Extent.Ymax.Should().Be(4);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task PublishedSdkQuery_PreservesWktOnlySpatialReferenceAndInt64Ids()
    {
        var handler = new ScriptedHandler(_ => Json("""
            {"objectIdFieldName":"OBJECTID",
             "spatialReference":{"wkt":"LOCAL_CS[\"Survey\"]","latestWkt":"LOCAL_CS[\"Survey latest\"]"},
             "features":[{"attributes":{"OBJECTID":9007199254740993},"geometry":null}]}
            """));
        using var http = new HttpClient(handler);
        ArcGisServiceRoot.TryParse(new Uri("https://gis.example.com/arcgis/rest/services/Survey/FeatureServer"), out var root)
            .Should().BeTrue();
        var sdk = new HonuaFeatureServerClient(http, root!.ToClientOptions());

        var result = await sdk.QueryAsync(root.ServiceId, 3, new FeatureServerQueryParams());

        result.SpatialReference!.Wkt.Should().Be("LOCAL_CS[\"Survey\"]");
        result.SpatialReference.LatestWkt.Should().Be("LOCAL_CS[\"Survey latest\"]");
        result.Features.Should().ContainSingle().Subject!.Attributes!["OBJECTID"].GetInt64()
            .Should().Be(9_007_199_254_740_993);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawMetadata_RetriesTransientTransportFailure_WithoutLosingUnknownProperties(bool layer)
    {
        var handler = new ScriptedHandler(request => request.Attempt == 1
            ? Json("{}", HttpStatusCode.ServiceUnavailable)
            : Json("""{"vendorProperty":null}"""));
        var client = CreateClient(handler);

        using var document = await ReadRawMetadataAsync(client, layer, maxRetries: 1);

        document.RootElement.GetProperty("vendorProperty").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        handler.Requests.Should().HaveCount(2);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawMetadata_RejectsDeclaredOversizedBody_WithoutRetry(bool layer)
    {
        var handler = new ScriptedHandler(_ => new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new DeclaredLengthContent(MigrationHttpContentReader.DefaultMaxResponseBytes + 1)
        });
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => ReadRawMetadataAsync(client, layer, maxRetries: 2));

        exception.Message.Should().Contain("exceeding");
        handler.Requests.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawMetadata_MalformedJson_ReportsSanitizedErrorWithoutRetry(bool layer)
    {
        var handler = new ScriptedHandler(_ => Json("{invalid-source-secret"));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadRawMetadataAsync(client, layer, maxRetries: 2));

        exception.Message.Should().Contain("Failed to parse ArcGIS JSON").And.NotContain("invalid-source-secret");
        exception.InnerException.Should().BeNull();
        handler.Requests.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawMetadata_CallerCancellation_PropagatesWithoutRetry(bool layer)
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new ScriptedHandler(_ =>
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            return Json("{}");
        });
        var client = CreateClient(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadRawMetadataAsync(client, layer, 2, cancellation.Token));

        handler.Requests.Should().ContainSingle();
    }

    private static Task<System.Text.Json.JsonDocument> ReadRawMetadataAsync(
        GeoServicesRestClient client, bool layer, int maxRetries, CancellationToken cancellationToken = default)
    {
        const string source = "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer";
        return layer
            ? client.GetLayerMetadataAsync(source, 3, maxRetries, 5, null, cancellationToken)
            : client.GetServiceMetadataAsync(source, maxRetries, 5, null, cancellationToken);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryFeaturesAsync_ObjectIdWindow_SendsIdsWithoutOffsetPaging()
    {
        var handler = new ScriptedHandler(_ => Json(PointFeatures));
        var client = CreateClient(handler);

        await client.QueryFeaturesAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, offset: 0, batchSize: 1000,
            whereClause: null, outFields: null, outSrid: null, timeoutSeconds: 5, maxRetries: 0, CancellationToken.None,
            objectIds: [17, 18]);

        var query = ParseQuery(handler.Requests.Single().Uri);
        query.Should().Contain("objectIds", "17,18")
            .And.Contain("where", "1=1")
            .And.Contain("outFields", "*")
            .And.NotContainKey("resultOffset")
            .And.NotContainKey("resultRecordCount");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryFeaturesAsync_EmptyObjectIdWindow_SendsNoRequest()
    {
        var handler = new ScriptedHandler(_ => Json(PointFeatures));
        var client = CreateClient(handler);

        var result = await client.QueryFeaturesAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, 0, 1000, null, null, null, 5, 0,
            CancellationToken.None, objectIds: []);

        result.Features.Should().BeEmpty();
        handler.Requests.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryFeaturesAsync_LongObjectIdWindow_PostsTheQueryWithCredentialHeader()
    {
        var handler = new ScriptedHandler(_ => Json(PointFeatures));
        var client = CreateClient(handler);
        var objectIds = Enumerable.Range(1_000_000, 400).Select(static id => (long)id).ToArray();

        await client.QueryFeaturesAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, 0, 1000, null, null, null, 5, 0,
            CancellationToken.None, TokenCredentials("post-secret"), objectIds);

        var request = handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.AbsolutePath.Should().Be("/arcgis/rest/services/Inspections/FeatureServer/0/query");
        request.Uri.Query.Should().BeEmpty();
        request.GeoServicesAuthorization.Should().Be("Bearer post-secret");
        var form = ParseForm(request.Body!);
        form["objectIds"].Should().Be(string.Join(',', objectIds));
        form["returnZ"].Should().Be("true");
        request.Body.Should().NotContain("post-secret");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryObjectIdsAndCount_ReturnSourceIdsAndCount()
    {
        var handler = new ScriptedHandler(request => ParseQuery(request.RequestUri!).ContainsKey("returnIdsOnly")
            ? Json("""{ "objectIdFieldName": "OBJECTID", "objectIds": [5, 9, 3000000001] }""")
            : Json("""{ "count": 3000000002 }"""));
        var client = CreateClient(handler);
        const string serviceUrl = "https://services.arcgis.com/Org123/arcgis/rest/services/Hydrants/FeatureServer";

        var ids = await client.QueryObjectIdsAsync(serviceUrl, 2, "TYPE = 1", 5, 0, CancellationToken.None);
        var count = await client.QueryFeatureCountAsync(serviceUrl, 2, "  ", 5, 0, CancellationToken.None);

        ids.Should().Equal(5, 9, 3_000_000_001);
        count.Should().Be(3_000_000_002);
        ParseQuery(handler.Requests[0].Uri).Should().Contain("where", "TYPE = 1").And.Contain("returnIdsOnly", "true");
        ParseQuery(handler.Requests[1].Uri).Should().Contain("where", "1=1").And.Contain("returnCountOnly", "true");
        handler.Requests.Should().OnlyContain(r => r.Uri.AbsolutePath == "/Org123/arcgis/rest/services/Hydrants/FeatureServer/2/query");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_MapsServiceRootMetadataFromTheSdkModel()
    {
        var handler = new ScriptedHandler(_ => Json("""
            {
              "currentVersion": 11.1,
              "serviceDescription": "Water utility",
              "description": "Hydrants and valves",
              "maxRecordCount": 2000,
              "capabilities": "Query, Extract",
              "supportedQueryFormats": "JSON, geoJSON, PBF",
              "spatialReference": { "wkid": 102100, "latestWkid": 3857 },
              "layers": []
            }
            """));
        var client = CreateClient(handler);

        var service = await client.DiscoverServiceAsync(
            "https://gis.example.com/arcgis/rest/services/Utilities/Water/FeatureServer", 5, 0, CancellationToken.None);

        handler.Requests.Single().Uri.PathAndQuery.Should().Be("/arcgis/rest/services/Utilities/Water/FeatureServer?f=json");
        service.ServiceUrl.Should().Be("https://gis.example.com/arcgis/rest/services/Utilities/Water/FeatureServer");
        service.ServiceName.Should().Be("Water utility");
        service.Description.Should().Be("Hydrants and valves");
        service.Version.Should().Be("11.1");
        service.MaxRecordCount.Should().Be(2000);
        service.SpatialReferenceWkid.Should().Be(102100);
        service.Capabilities.Should().Equal("Query", "Extract");
        service.SupportedQueryFormats.Should().Equal("JSON", "geoJSON", "PBF");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_OmittedMaxRecordCountAndSpatialReference_StayUnadvertised()
    {
        var handler = new ScriptedHandler(_ => Json("""{ "layers": [] }"""));
        var client = CreateClient(handler);

        var service = await client.DiscoverServiceAsync(
            "https://gis.example.com/arcgis/rest/services/Basemap/Parcels/MapServer", 5, 0, CancellationToken.None);

        service.ServiceName.Should().Be("Parcels");
        service.MaxRecordCount.Should().BeNull();
        service.SpatialReferenceWkid.Should().BeNull();
        service.Description.Should().BeNull();
        service.Version.Should().BeNull();
        service.SupportedQueryFormats.Should().Equal("JSON");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAttachmentsAsync_ReturnsSourceAttachmentMetadata()
    {
        var handler = new ScriptedHandler(_ => Json("""
            {
              "attachmentGroups": [
                {
                  "parentObjectId": 17,
                  "parentGlobalId": "{6A3C0D5B-1F0E-4C55-9A2B-7D5E4B7B8C10}",
                  "attachmentInfos": [
                    { "id": 501, "name": "valve.jpg", "contentType": "image/jpeg", "size": 20480, "keywords": "inspection" },
                    { "id": 502, "name": "notes.pdf", "contentType": "application/pdf", "size": 1024 }
                  ]
                }
              ]
            }
            """));
        var client = CreateClient(handler);

        var response = await client.QueryAttachmentsAsync(
            "https://services.arcgis.com/Org123/arcgis/rest/services/Hydrants/FeatureServer", 0, [17, 18], 5, 0, CancellationToken.None);

        var request = handler.Requests.Single();
        request.Uri.AbsolutePath.Should().Be("/Org123/arcgis/rest/services/Hydrants/FeatureServer/0/queryAttachments");
        ParseQuery(request.Uri).Should().Contain("objectIds", "17,18").And.Contain("returnUrl", "false");
        var group = response.AttachmentGroups.Should().ContainSingle().Subject;
        group.ParentObjectId.Should().Be(17);
        group.ParentGlobalId.Should().Be("{6A3C0D5B-1F0E-4C55-9A2B-7D5E4B7B8C10}");
        group.AttachmentInfos!.Select(static info => (info.Id, info.Name, info.ContentType, info.Size, info.Keywords))
            .Should().Equal(
                (501L, "valve.jpg", "image/jpeg", 20480L, "inspection"),
                (502L, "notes.pdf", "application/pdf", 1024L, (string?)null));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryAttachmentsAsync_ErrorEnvelope_IsRejectedInsteadOfReadAsNoAttachments()
    {
        var handler = new ScriptedHandler(_ => Json("""{ "error": { "code": 400, "message": "queryAttachments not supported" } }"""));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.QueryAttachmentsAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, [17], 5, 2, CancellationToken.None));

        exception.Message.Should().StartWith("ArcGIS response error 400 for 'https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer/0/queryAttachments'")
            .And.Contain("queryAttachments not supported");
        handler.Requests.Should().ContainSingle("an HTTP-200 error envelope is a definitive answer and is not retried");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DownloadAttachmentAsync_StreamsSourceBytesWithCredentialHeader()
    {
        var payload = Enumerable.Range(0, 70_000).Select(static i => (byte)(i % 251)).ToArray();
        var handler = new ScriptedHandler(_ =>
        {
            var response = new CallerOwnedHttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return response;
        });
        var client = CreateClient(handler);

        await using (var download = await client.DownloadAttachmentAsync(
            "https://gis.example.com/arcgis/rest/services/Utilities/Water/MapServer", 4, 17, 501, 5, 0, CancellationToken.None,
            TokenCredentials("download-secret")))
        {
            using var buffer = new MemoryStream();
            await download.Content.CopyToAsync(buffer);
            buffer.ToArray().Should().Equal(payload);
            download.ContentType.Should().Be("image/jpeg");
            download.ContentLength.Should().Be(payload.Length);
        }

        var request = handler.Requests.Single();
        request.Uri.AbsolutePath.Should().Be("/arcgis/rest/services/Utilities/Water/MapServer/4/17/attachments/501");
        request.Uri.Query.Should().BeEmpty();
        request.GeoServicesAuthorization.Should().Be("Bearer download-secret");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DownloadAttachmentAsync_DisallowedResolution_SendsNoRequest()
    {
        var handler = new ScriptedHandler(_ => Json("{}"));
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.7") }));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.DownloadAttachmentAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, 17, 501, 5, 0, CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.QueryFeaturesAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, 0, 10, null, null, null, 5, 0, CancellationToken.None));

        handler.Requests.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Credentials_AreSentAsHeadersAndNeverInTheRequestUrl()
    {
        var handler = new ScriptedHandler(_ => Json("""{ "count": 1 }"""));
        var client = CreateClient(handler);
        const string serviceUrl = "https://gis.example.com/arcgis/rest/services/Private/FeatureServer";

        await client.QueryFeatureCountAsync(serviceUrl, 0, null, 5, 0, CancellationToken.None, TokenCredentials("token-secret"));
        await client.QueryFeatureCountAsync(serviceUrl, 0, null, 5, 0, CancellationToken.None, new GeoservicesCredentialDescriptor
        {
            Mode = GeoservicesAuthenticationModes.Basic,
            Username = "scanner",
            Password = "private-password"
        });

        handler.Requests[0].GeoServicesAuthorization.Should().Be("Bearer token-secret");
        handler.Requests[0].Authorization.Should().BeNull();
        handler.Requests[1].Authorization.Should().Be("Basic c2Nhbm5lcjpwcml2YXRlLXBhc3N3b3Jk");
        handler.Requests[1].GeoServicesAuthorization.Should().BeNull();
        handler.Requests.Should().OnlyContain(r =>
            !r.Uri.ToString().Contains("token", StringComparison.OrdinalIgnoreCase)
            && !r.Uri.ToString().Contains("private-password", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ErrorEnvelope_IsSanitizedAndNotRetried()
    {
        var handler = new ScriptedHandler(_ => Json("""
            { "error": { "code": 400, "message": "Unable to complete operation.", "details": ["'where' parameter is invalid"] } }
            """));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.QueryFeaturesAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, 0, 10, "BAD(", null, null, 5, 3,
            CancellationToken.None, TokenCredentials("envelope-secret")));

        exception.Message.Should().Be(
            "ArcGIS response error 400 for 'https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer/0/query': "
            + "Unable to complete operation.. Details: 'where' parameter is invalid");
        exception.Message.Should().NotContain("envelope-secret");
        handler.Requests.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(498, nameof(GeoServicesAuthenticationFailureKind.CredentialExpired))]
    [InlineData(499, nameof(GeoServicesAuthenticationFailureKind.CredentialRequired))]
    [InlineData(403, nameof(GeoServicesAuthenticationFailureKind.CredentialDenied))]
    public async Task AuthenticationErrorEnvelope_MapsToCredentialDiagnostics(int code, string expectedKind)
    {
        var handler = new ScriptedHandler(_ => Json($$"""{ "error": { "code": {{code}}, "message": "Token secret-in-body is not valid" } }"""));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<GeoServicesAuthenticationException>(() => client.QueryObjectIdsAsync(
            "https://gis.example.com/arcgis/rest/services/Private/FeatureServer", 0, null, 5, 2, CancellationToken.None,
            TokenCredentials("expired-secret")));

        exception.Kind.ToString().Should().Be(expectedKind);
        exception.UpstreamStatusCode.Should().Be(code);
        exception.Message.Should().NotContain("secret");
        handler.Requests.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false, nameof(GeoServicesAuthenticationFailureKind.CredentialRequired))]
    [InlineData(HttpStatusCode.Unauthorized, true, nameof(GeoServicesAuthenticationFailureKind.CredentialDenied))]
    [InlineData(HttpStatusCode.Forbidden, true, nameof(GeoServicesAuthenticationFailureKind.CredentialDenied))]
    public async Task AuthenticationStatus_MapsToCredentialDiagnosticsWithoutRetry(
        HttpStatusCode status, bool withCredentials, string expectedKind)
    {
        var handler = new ScriptedHandler(_ => Json("""{ "error": { "message": "denied" } }""", status));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<GeoServicesAuthenticationException>(() => client.QueryAttachmentsAsync(
            "https://gis.example.com/arcgis/rest/services/Private/FeatureServer", 0, [1], 5, 2, CancellationToken.None,
            withCredentials ? TokenCredentials("status-secret") : null));

        exception.Kind.ToString().Should().Be(expectedKind);
        exception.UpstreamStatusCode.Should().Be((int)status);
        handler.Requests.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TransientServerError_IsRetriedThenSucceeds()
    {
        var handler = new ScriptedHandler(request => request.Attempt == 1
            ? Json("""{ "error": { "code": 503, "message": "busy" } }""", HttpStatusCode.ServiceUnavailable)
            : Json("""{ "count": 42 }"""));
        var client = CreateClient(handler);

        var count = await client.QueryFeatureCountAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, null, 5, 1, CancellationToken.None);

        count.Should().Be(42);
        handler.Requests.Should().HaveCount(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TransientServerError_WhenRetriesExhausted_SurfacesSanitizedStatus()
    {
        var handler = new ScriptedHandler(_ => Json("""{ "error": { "code": 502, "message": "upstream body detail" } }""", HttpStatusCode.BadGateway));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.QueryObjectIdsAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, null, 5, 0, CancellationToken.None));

        exception.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        exception.Message.Should().NotContain("upstream body detail");
        handler.Requests.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TooManyRequests_HonoursRetryAfter()
    {
        var handler = new ScriptedHandler(request =>
        {
            if (request.Attempt > 1)
            {
                return Json(PointFeatures);
            }

            var throttled = Json("""{ "error": { "code": 429, "message": "rate limited" } }""", HttpStatusCode.TooManyRequests);
            throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return throttled;
        });
        var logger = new RecordingLogger<GeoServicesRestClient>();
        var client = CreateClient(handler, logger: logger);
        var stopwatch = Stopwatch.StartNew();

        var result = await client.QueryFeaturesAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, 0, 2, null, null, null, 10, 1,
            CancellationToken.None);

        var retryEntry = logger.Entries.Should().ContainSingle(static e => e.EventId.Id == 7504).Subject;
        var delaySeconds = ((IEnumerable<KeyValuePair<string, object?>>)retryEntry.State!)
            .Single(static p => p.Key == "DelaySeconds").Value.Should().BeOfType<double>().Subject;
        delaySeconds.Should().BeApproximately(3.0, 0.01,
            "the 3 s Retry-After replaces the 1.6-2.4 s default first-retry backoff window");
        stopwatch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(2900),
            "the 3 s Retry-After exceeds the 1.6-2.4 s default first-retry backoff window");
        result.Features.Should().HaveCount(2);
        handler.Requests.Should().HaveCount(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DeclaredOversizedBody_FailsWithoutBufferingOrRetry()
    {
        var handler = new ScriptedHandler(_ => new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new DeclaredLengthContent(MigrationHttpContentReader.DefaultMaxResponseBytes + 1)
        });
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.QueryFeaturesAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, 0, 10, null, null, null, 5, 2,
            CancellationToken.None));

        exception.Message.Should().Be(
            $"Migration source response declares {MigrationHttpContentReader.DefaultMaxResponseBytes + 1} bytes, "
            + $"exceeding the {MigrationHttpContentReader.DefaultMaxResponseBytes}-byte limit.");
        handler.Requests.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task UndeclaredOversizedBody_StopsReadingAtTheLimit()
    {
        EndlessStream? body = null;
        var handler = new ScriptedHandler(_ =>
        {
            body = new EndlessStream();
            var content = new StreamContent(body);
            content.Headers.ContentLength = null;
            return new CallerOwnedHttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.QueryObjectIdsAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, null, 30, 0, CancellationToken.None));

        exception.Message.Should().Be($"Migration source response exceeded the {MigrationHttpContentReader.DefaultMaxResponseBytes}-byte limit.");
        body!.BytesRead.Should().BeLessThanOrEqualTo(MigrationHttpContentReader.DefaultMaxResponseBytes + (64 * 1024));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CallerCancellation_PropagatesWithoutRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new ScriptedHandler(_ =>
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            return Json("{}");
        });
        var client = CreateClient(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.QueryFeaturesAsync(
            "https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer", 0, 0, 10, null, null, null, 5, 3,
            cancellation.Token));

        handler.Requests.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("https://gis.example.com/arcgis/rest/services/Inspections/FeatureServer/0/query")]
    // A GSR service root names its service before the type segment; a bare host-level
    // FeatureServer has no service id the SDK can address.
    [InlineData("https://gis.example.com/FeatureServer")]
    public async Task NonServiceRootUrl_IsRejectedWithoutRequest(string serviceUrl)
    {
        var handler = new ScriptedHandler(_ => Json("{}"));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.QueryFeatureCountAsync(
            serviceUrl, 0, null, 5, 0, CancellationToken.None));

        exception.Message.Should().Contain("service root");
        handler.Requests.Should().BeEmpty();
    }

    private static GeoServicesRestClient CreateClient(
        HttpMessageHandler handler,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
        ILogger<GeoServicesRestClient>? logger = null)
        => new(
            new HttpClient(handler),
            logger ?? NullLogger<GeoServicesRestClient>.Instance,
            resolver ?? ((_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })));

    private static GeoservicesCredentialDescriptor TokenCredentials(string token) => new()
    {
        Mode = GeoservicesAuthenticationModes.Token,
        AccessToken = token
    };

    private static CallerOwnedHttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new CallerOwnedHttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Dictionary<string, string> ParseQuery(Uri uri) => ParseForm(uri.Query.TrimStart('?'));

    private static Dictionary<string, string> ParseForm(string encoded)
        => encoded.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(static pair => pair.Split('=', 2))
            .ToDictionary(
                static parts => Uri.UnescapeDataString(parts[0].Replace('+', ' ')),
                static parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : string.Empty,
                StringComparer.Ordinal);

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? GeoServicesAuthorization, string? Body);

    private sealed class ScriptedHandler(Func<ScriptedRequest, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];

        public IReadOnlyList<RecordedRequest> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var geoServicesAuth = request.Headers.TryGetValues("X-Esri-Authorization", out var values) ? values.Single() : null;
            int attempt;
            lock (_requests)
            {
                _requests.Add(new RecordedRequest(
                    request.Method,
                    request.RequestUri!,
                    request.Headers.Authorization?.ToString(),
                    geoServicesAuth,
                    body));
                attempt = _requests.Count;
            }

            // HttpClient owns and disposes the returned response.
            return respond(new ScriptedRequest(request.RequestUri!, attempt, geoServicesAuth));
        }
    }

    private sealed record ScriptedRequest(Uri RequestUri, int Attempt, string? GeoServicesAuthorization = null);

    private sealed class DeclaredLengthContent(long declaredLength) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new InvalidOperationException("An oversized declared body must not be read.");

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength;
            return true;
        }
    }

    private sealed class EndlessStream : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill((byte)' ');
            BytesRead += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Fill((byte)' ');
            BytesRead += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
