// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminLayerExtrusionTests
    : IClassFixture<AdminLayerExtrusionTests.SeededHost>, IAsyncLifetime
{
    private const string Route = "/api/v1/admin/metadata/layers/0/extrusion";
    private const string ValidBody = """{"extrusion":{"heightField":"population","unit":"Feet","defaultHeight":3}}""";
    private const string SymbologyBody = """
        {"symbology3D":{"defaultColor":{"red":10,"green":20,"blue":30},"defaultOpacity":0.5,"rules":[
          {"attribute":"population","comparison":"greaterThan","value":1000.50,"color":{"red":255,"green":0,"blue":0},"opacity":0.8,"visible":true},
          {"attribute":"is_capital","value":true,"visible":false},
          {"attribute":"name","comparison":"notEquals","value":"Springfield","visible":true}]}}
        """;

    private readonly SeededHost _host;
    private readonly WebAppFixture _fixture;

    public AdminLayerExtrusionTests(SeededHost host)
    {
        _host = host;
        _fixture = host.Application;
    }

    public Task InitializeAsync() => _host.RestoreSeededStateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public sealed class SeededHost() : SeededMetadataHost(new WebAppFixture()
        .ConfigureWebHost(builder => builder.UseEnvironment("Test")
            .UseSetting("HONUA_DEV_AUTH", "false")
            .UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword)));

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task Extrusion_SetThenClear_IsServedThenWithdrawn()
    {
        using var client = _fixture.CreateAdminClient();

        using var set = await PutAsync(client, ValidBody);

        set.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await ReadAsync(client);
        saved.GetProperty("storageLayerId").GetInt32().Should().Be(0);
        saved.GetProperty("extrusion").GetProperty("heightField").GetString().Should().Be("population");
        saved.GetProperty("extrusion").GetProperty("unit").GetString().Should().Be("feet");
        saved.GetProperty("extrusion").GetProperty("defaultHeight").GetDouble().Should().Be(3);
        (await ServedHeightFieldAsync(client)).Should().Be("population");

        using var clear = await PutAsync(client, """{"clearExtrusion":true}""");

        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(client)).GetProperty("extrusion").ValueKind.Should().Be(JsonValueKind.Null);
        (await ServedHeightFieldAsync(client)).Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Symbology_Set_RoundTripsAndDrivesTheSceneSymbology()
    {
        using var client = _fixture.CreateAdminClient();

        using var response = await PutAsync(client, SymbologyBody);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var symbology = (await ReadAsync(client)).GetProperty("symbology3D");
        symbology.GetProperty("defaultColor").GetProperty("green").GetInt32().Should().Be(20);
        symbology.GetProperty("defaultOpacity").GetDouble().Should().Be(0.5);
        var rules = symbology.GetProperty("rules").EnumerateArray().ToArray();
        rules.Select(rule => rule.GetProperty("comparison").GetString()).Should().Equal("greaterThan", "equals", "notEquals");
        rules.Select(rule => rule.GetProperty("value").GetString()).Should().Equal("1000.50", "True", "Springfield");
        rules[0].GetProperty("color").GetProperty("red").GetInt32().Should().Be(255);

        var stored = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[0].Symbology3D;
        Symbology3DResolver.Resolve(stored, new Dictionary<string, object?> { ["population"] = 2000 })
            .Color.Should().Be(new Symbology3DColor(255, 0, 0));
        Symbology3DResolver.Resolve(stored, new Dictionary<string, object?> { ["is_capital"] = true })
            .Visible.Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_OneSection_KeepsTheOther()
    {
        using var client = _fixture.CreateAdminClient();
        using var extrusion = await PutAsync(client, ValidBody);
        using var symbology = await PutAsync(client, SymbologyBody);

        (await ReadAsync(client)).GetProperty("extrusion").GetProperty("heightField").GetString().Should().Be("population");

        using var clear = await PutAsync(client, """{"clearSymbology3D":true}""");

        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await ReadAsync(client);
        saved.GetProperty("symbology3D").ValueKind.Should().Be(JsonValueKind.Null);
        saved.GetProperty("extrusion").GetProperty("heightField").GetString().Should().Be("population");
    }

    [IntegrationTheory]
    [InlineData("""{"extrusion":{"unit":"meters"}}""", "EXTRUSION_HEIGHT_FIELD_MISSING")]
    [InlineData("""{"extrusion":{"heightField":"missing"}}""", "EXTRUSION_HEIGHT_FIELD_NOT_FOUND")]
    [InlineData("""{"extrusion":{"heightField":"name"}}""", "EXTRUSION_HEIGHT_FIELD_TYPE_INVALID")]
    [InlineData("""{"extrusion":{"heightField":"population","baseHeightField":"missing"}}""", "EXTRUSION_BASE_FIELD_NOT_FOUND")]
    [InlineData("""{"extrusion":{"heightField":"population","unit":"cubits"}}""", "EXTRUSION_UNIT_UNRECOGNIZED")]
    [InlineData("""{"extrusion":{"heightField":"population","defaultHeight":-1}}""", "EXTRUSION_NEGATIVE_DEFAULT_HEIGHT")]
    [InlineData("""{"symbology3D":{"defaultOpacity":1.5}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"defaultColor":{"red":256,"green":0,"blue":0}}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"missing"}]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"value":1}]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[null]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"population","comparison":"like"}]}}""", "SYMBOLOGY3D_INVALID")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_InvalidSection_Returns422WithItsCodeAndStoresNothing(string body, string expectedCode)
    {
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await PutAsync(client, body);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("code").GetString().Should().Be(expectedCode);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
    }

    [IntegrationTheory]
    [InlineData("""{"extrusion":{"heightField":"population"},"clearExtrusion":true}""")]
    [InlineData("""{"symbology3D":{"defaultOpacity":1},"clearSymbology3D":true}""")]
    [InlineData("""{"extrusion":{"heightField":"population","defaultHeight":1e999}}""")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"population","value":{"a":1}}]}}""")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_MalformedRequest_Returns400AndStoresNothing(string body)
    {
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await PutAsync(client, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Route_AnonymousOrReader_IsRefused()
    {
        using var anonymous = _fixture.CreateClient();
        using var reader = await CreateReaderClientAsync();

        using var anonymousRead = await anonymous.GetAsync(Route);
        using var anonymousWrite = await PutAsync(anonymous, ValidBody);
        using var readerRead = await reader.GetAsync(Route);
        using var readerWrite = await PutAsync(reader, ValidBody);

        anonymousRead.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        anonymousWrite.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        readerRead.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        readerWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Route_UnpublishedLayer_ReturnsNotFound()
    {
        const string missing = "/api/v1/admin/metadata/layers/999999/extrusion";
        using var client = _fixture.CreateAdminClient();
        using var content = new StringContent(ValidBody, Encoding.UTF8, "application/json");

        using var read = await client.GetAsync(missing);
        using var write = await client.PutAsync(missing, content);

        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        write.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<string?> ServedHeightFieldAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/rest/services/test/FeatureServer/0?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var layer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return layer.RootElement.TryGetProperty("extrusionInfo", out var info) && info.ValueKind == JsonValueKind.Object
            ? info.GetProperty("heightField").GetString()
            : null;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client)
    {
        using var response = await client.GetAsync(Route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Clone();
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.PutAsync(Route, content);
    }

    private async Task<HttpClient> CreateReaderClientAsync()
    {
        var key = await _fixture.GetService<IAdminApiKeyStore>().CreateAsync(
            $"metadata-reader-{Guid.NewGuid():N}", ["studio:enduser"], null, null, default);
        return _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key.Key));
    }
}
