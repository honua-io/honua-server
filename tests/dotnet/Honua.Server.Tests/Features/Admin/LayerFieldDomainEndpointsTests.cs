// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
public sealed class LayerFieldDomainEndpointsTests : IAsyncLifetime
{
    // The related layer has persisted field rows for an integer field.
    private const int LayerId = WebAppFixture.TestLayerId + 1;
    private const string RangeDomain = """{"name":"related-range","type":"range","range":[0,5]}""";
    private readonly WebAppFixture _fixture = new();
    private HttpClient _admin = null!;

    private static string FieldsRoute => FieldsRouteFor(LayerId);

    private static string FieldsRouteFor(int layerId) => $"/api/v1/admin/metadata/layers/{layerId}/fields";

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _admin = _fixture.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        using var reset = await PutFieldAsync("""{"name":"related_id","alias":"Foreign key to origin layer","hidden":false}""");
        using var resetRating = await PutFieldAsync(
            WebAppFixture.TestLayerId, """{"name":"rating","alias":"City rating","hidden":false}""");
        _admin.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task UpdateLayerFields_RangeDomain_IsStoredAndServed()
    {
        using var response = await PutFieldAsync($$"""{"name":"related_id","domain":{{RangeDomain}}}""");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var domain = await ReadServedDomainAsync("related_id");
        domain.GetProperty("type").GetString().Should().Be("range");
        domain.GetProperty("range").EnumerateArray().Select(bound => bound.GetDouble()).Should().Equal(0, 5);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task UpdateLayerFields_AliasChangeResendingCurrentRangeDomain_Succeeds()
    {
        using var created = await PutFieldAsync($$"""{"name":"related_id","domain":{{RangeDomain}}}""");
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());

        using var renamed = await PutFieldAsync($$"""{"name":"related_id","alias":"Score","hidden":true,"domain":{{RangeDomain}}}""");

        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync());
    }

    [IntegrationTheory]
    [InlineData("""{"name":"related_id","domain":{"name":"r","type":"range","range":[5,0]}}""")]
    [InlineData("""{"name":"related_id","domain":{"name":"r","type":"range","range":[0]}}""")]
    [InlineData("""{"name":"related_id","domain":{"name":"r","type":"range","range":["low","high"]}}""")]
    [InlineData("""{"name":"related_id","domain":{"name":"r","type":"range","range":[0.5,10]}}""")]
    [InlineData("""{"name":"name","domain":{"name":"r","type":"range","range":[0,10]}}""")]
    [InlineData("""{"name":"related_id","domain":{"name":"c","type":"codedValue","codedValues":[{"code":"abc","name":"A"}]}}""")]
    [InlineData("""{"name":"related_id","domain":{"name":"c","type":"unknown"}}""")]
    [InlineData("""{"name":"related_id","domain":{"name":"r","type":"range","range":[0,2147483648]}}""")]
    [InlineData("""{"name":"related_id","domain":{"name":"c","type":"codedValue","codedValues":[{"code":1,"name":"A"},{"code":"1","name":"B"}]}}""")]
    [InlineData("""{"name":"related_id","domain":{"name":"c","type":"codedValue","codedValues":[{"name":"A"}]}}""")]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task UpdateLayerFields_DomainNotMatchingFieldType_ReturnsBadRequest(string field)
    {
        using var response = await PutFieldAsync(field);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task UpdateLayerFields_NumericCodesSentAsText_AreServedAsNumbers()
    {
        using var response = await PutFieldAsync(
            """{"name":"related_id","domain":{"name":"size","type":"codedValue","codedValues":[{"code":"1","name":"Small"},{"code":2,"name":"Large"}]}}""");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        using var stored = JsonDocument.Parse(await _admin.GetStringAsync(FieldsRoute));
        stored.RootElement.GetProperty("data").GetProperty("fields").EnumerateArray()
            .Single(field => field.GetProperty("name").GetString() == "related_id")
            .GetProperty("domain").GetProperty("codedValues").EnumerateArray()
            .Select(value => value.GetProperty("code").ValueKind)
            .Should().AllBeEquivalentTo(JsonValueKind.Number);
        var domain = await ReadServedDomainAsync("related_id");
        domain.GetProperty("codedValues").EnumerateArray()
            .Select(value => value.GetProperty("code").ValueKind)
            .Should().AllBeEquivalentTo(JsonValueKind.Number);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task UpdateLayerFields_TinyCodeOnDoubleField_KeepsItsValue()
    {
        using var response = await PutFieldAsync(
            WebAppFixture.TestLayerId,
            """{"name":"rating","domain":{"name":"tiny","type":"codedValue","codedValues":[{"code":"1e-30","name":"Tiny"},{"code":0,"name":"Zero"}]}}""");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var domain = await ReadServedDomainAsync(WebAppFixture.TestLayerId, "rating");
        domain.GetProperty("codedValues").EnumerateArray()
            .Select(value => value.GetProperty("code").GetDouble())
            .Should().Equal(1e-30, 0);
    }

    private Task<HttpResponseMessage> PutFieldAsync(string fields) => PutFieldAsync(LayerId, fields);

    private async Task<HttpResponseMessage> PutFieldAsync(int layerId, string fields)
    {
        using var content = new StringContent($$"""{"fields":[{{fields}}]}""", Encoding.UTF8, "application/json");
        return await _admin.PutAsync(FieldsRouteFor(layerId), content);
    }

    private Task<JsonElement> ReadServedDomainAsync(string fieldName) => ReadServedDomainAsync(LayerId, fieldName);

    private async Task<JsonElement> ReadServedDomainAsync(int layerId, string fieldName)
    {
        using var anonymous = _fixture.CreateClient();
        var payload = await anonymous.GetStringAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{layerId}?f=json");
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("fields").EnumerateArray()
            .Single(field => field.GetProperty("name").GetString() == fieldName)
            .GetProperty("domain").Clone();
    }
}
