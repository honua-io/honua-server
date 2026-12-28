// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Grpc.Core;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols;

public sealed partial class FeatureETagAgreementTests
{
    private readonly record struct FeatureTarget
    {
        public required string FeatureId { get; init; }
        public string? CreatedETag { get; init; }
        public required string ODataPath { get; init; }
        public required string WfsFid { get; init; }
    }

    private readonly record struct ConditionalWrite
    {
        public required HttpMethod Method { get; init; }
        public required string Path { get; init; }
        public required string IfMatch { get; init; }
        public required HttpContent Content { get; init; }
    }

    [IntegrationTest]
    [Operation(Operations.Query, Operations.Update)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /odata/Layers({layerId})/Features({objectId})")]
    [Endpoint("PATCH /odata/Layers({layerId})/Features({objectId})")]
    [Endpoint("GET /wfs")]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    public async Task CrossProtocolIfMatch_AcceptsSharedETagAndRejectsStaleTokenAfterWriteOnAnyProtocol()
    {
        var target = await CreateFeatureTargetAsync("handoff-start");
        var wfsTag = await ReadETagAsync(GetFeatureByIdPath(target.WfsFid));
        wfsTag.Should().NotBeNullOrWhiteSpace();

        var afterOgcPatchTag = await SendIfMatchOkAsync(new ConditionalWrite
        {
            Method = HttpMethod.Patch,
            Path = $"{ItemsPath}/{target.FeatureId}",
            IfMatch = wfsTag!,
            Content = new StringContent("""{"properties":{"name":"ogc-patch-with-wfs-etag"}}""", Encoding.UTF8, "application/merge-patch+json"),
        });
        var currentTag = await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid);
        WithoutConfigurationGeneration(afterOgcPatchTag).Should().Be(currentTag);
        currentTag.Should().NotBe(wfsTag);

        await AssertIfMatchPreconditionFailedAsync(new ConditionalWrite
        {
            Method = HttpMethod.Patch,
            Path = target.ODataPath,
            IfMatch = wfsTag!,
            Content = Json("""{"Attributes":{"name":"stale-odata-patch"}}"""),
        });

        await AssertGrpcWriteInvalidatesHttpIfMatchAsync(target);
    }

    private async Task AssertGrpcWriteInvalidatesHttpIfMatchAsync(FeatureTarget target)
    {
        var odataTag = await ReadETagAsync(target.ODataPath);
        await SendIfMatchOkAsync(new ConditionalWrite
        {
            Method = HttpMethod.Put,
            Path = $"{ItemsPath}/{target.FeatureId}",
            IfMatch = odataTag!,
            Content = GeoJson("ogc-put-with-odata-etag"),
        });
        var preGrpcTag = await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid);

        await UpdateViaGrpcAsync(long.Parse(target.FeatureId, CultureInfo.InvariantCulture), "grpc-invalidates-http-etag");
        (await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid)).Should().NotBe(preGrpcTag);

        await AssertIfMatchPreconditionFailedAsync(new ConditionalWrite
        {
            Method = HttpMethod.Put,
            Path = $"{ItemsPath}/{target.FeatureId}",
            IfMatch = preGrpcTag,
            Content = GeoJson("stale-ogc-put"),
        });
        await AssertIfMatchPreconditionFailedAsync(new ConditionalWrite
        {
            Method = HttpMethod.Patch,
            Path = target.ODataPath,
            IfMatch = preGrpcTag,
            Content = Json("""{"Attributes":{"name":"stale-odata"}}"""),
        });
    }

    [IntegrationTheory]
    [InlineData("gml")]
    [InlineData("csv")]
    [InlineData("html")]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task OgcSingleItem_NonJsonFormats_EmitSharedETagAndHonorConditionalHeaders(string format)
    {
        var (featureId, createdETag) = await CreateTaggedFeatureAsync($"ogc-format-{format}");
        var path = $"{ItemsPath}/{featureId}?f={format}";

        using var initial = await _client.GetAsync(path);
        var body = await initial.Content.ReadAsStringAsync();
        initial.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var fullETag = initial.Headers.ETag?.ToString();
        fullETag.Should().NotBeNullOrWhiteSpace();
        WithoutConfigurationGeneration(fullETag).Should().Be(createdETag);
        if (format == "gml")
        {
            body.Should().Contain("<app:Feature").And.NotContain("<wfs:FeatureCollection");
        }

        using var notModifiedReq = new HttpRequestMessage(HttpMethod.Get, path);
        notModifiedReq.Headers.TryAddWithoutValidation("If-None-Match", fullETag);
        using var notModified = await _client.SendAsync(notModifiedReq);
        notModified.StatusCode.Should().Be(HttpStatusCode.NotModified);

        using var staleReq = new HttpRequestMessage(HttpMethod.Get, path);
        staleReq.Headers.TryAddWithoutValidation("If-Match", "\"stale-etag-value\"");
        using var stale = await _client.SendAsync(staleReq);
        stale.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
    }

    private async Task<FeatureTarget> CreateFeatureTargetAsync(string name)
    {
        var (featureId, createdETag) = await CreateTaggedFeatureAsync(name);
        var odataPath = $"/odata/Layers({await EditableLayerRoundTrip.FindODataLayerIdAsync(_client)})/Features({featureId})";
        var wfsFid = (await ReadGeoJsonFeaturesAsync(string.Empty))
            .Select(static feature => feature!["id"]!.ToString())
            .Single(id => id.EndsWith($".{featureId}", StringComparison.Ordinal));
        return new FeatureTarget
        {
            FeatureId = featureId,
            CreatedETag = createdETag,
            ODataPath = odataPath,
            WfsFid = wfsFid,
        };
    }

    private async Task<(string? HeaderTag, string? BodyTag)> ReadODataETagsAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var bodyTag = JsonNode.Parse(body)?["@odata.etag"]?.GetValue<string>();
        return (response.Headers.ETag?.ToString(), bodyTag);
    }

    private async Task<string?> SendTaggedOkAsync(HttpMethod method, string path, HttpContent content)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {path} answered {(int)response.StatusCode}: {body}");
        return response.Headers.ETag?.ToString();
    }

    private async Task<string?> SendIfMatchOkAsync(ConditionalWrite write)
    {
        using var request = new HttpRequestMessage(write.Method, write.Path) { Content = write.Content };
        request.Headers.TryAddWithoutValidation("If-Match", write.IfMatch);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{write.Method} {write.Path} with If-Match {write.IfMatch} answered {(int)response.StatusCode}: {body}");
        return response.Headers.ETag?.ToString();
    }

    private async Task AssertIfMatchPreconditionFailedAsync(ConditionalWrite write)
    {
        using var request = new HttpRequestMessage(write.Method, write.Path) { Content = write.Content };
        request.Headers.TryAddWithoutValidation("If-Match", write.IfMatch);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed, $"{write.Method} {write.Path} with stale If-Match {write.IfMatch}: {body}");
    }

    private async Task UpdateViaGrpcAsync(long objectId, string name)
    {
        var grpc = new Proto.FeatureService.FeatureServiceClient(_grpcChannel);
        var headers = new Metadata
        {
            { "X-API-Key", WebAppFixture.SharedAdminPassword },
            { "X-Honua-Test-Schema", roundTrip.Host.CurrentSchema! },
        };
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = _layer.ServiceName,
            LayerId = _layer.LayerIndex,
        };
        request.Updates.Add(new Proto.Feature
        {
            Id = objectId,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = name } },
        });
        var reply = await grpc.ApplyEditsAsync(request, headers);
        reply.Error.Should().BeNull();
        reply.UpdateResults.Should().ContainSingle(r => r.Success && r.ObjectId == objectId);
    }

    private async Task UpdateViaGeoServicesAsync(long objectId, string name)
    {
        var updatesJson = $$$"""[{"attributes":{"id":{{{objectId}}},"name":"{{{name}}}"}}]""";
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["updates"] = updatesJson,
        });
        var path = $"/rest/services/{_layer.ServiceName}/FeatureServer/{_layer.LayerIndex}/applyEdits";
        var body = await SendOkAsync(HttpMethod.Post, path, content);
        var parsed = JsonNode.Parse(body)!;
        parsed["updateResults"]!.AsArray().Should().ContainSingle(r => r!["success"]!.GetValue<bool>());
    }
}
