// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Server.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminLayerExtrusionTests
    : IClassFixture<AdminLayerConfigurationHost>, IAsyncLifetime
{
    private const string Route = "/api/v1/admin/metadata/layers/0/extrusion";
    private const string ValidBody = """{"extrusion":{"heightField":"population","unit":"Feet","defaultHeight":3}}""";
    private const string SymbologyBody = """
        {"symbology3D":{"defaultColor":{"red":10,"green":20,"blue":30},"defaultOpacity":0.5,"rules":[
          {"attribute":"population","comparison":"greaterThan","value":1000.50,"color":{"red":255,"green":0,"blue":0},"opacity":0.8,"visible":true},
          {"attribute":"notes","value":true,"visible":false},
          {"attribute":"name","comparison":"notEquals","value":"Springfield","visible":true}]}}
        """;

    private readonly AdminLayerConfigurationHost _host;
    private readonly WebAppFixture _fixture;

    public AdminLayerExtrusionTests(AdminLayerConfigurationHost host)
    {
        _host = host;
        _fixture = host.Application;
    }

    public Task InitializeAsync() => _host.RestoreSeededStateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task Extrusion_SetThenClear_IsServedThenWithdrawn()
    {
        using var client = _fixture.CreateAdminClient();

        using var set = await client.PutJsonAsync(Route, ValidBody);

        set.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await client.ReadDataAsync(Route);
        saved.GetProperty("storageLayerId").GetInt32().Should().Be(0);
        saved.GetProperty("extrusion").GetProperty("heightField").GetString().Should().Be("population");
        saved.GetProperty("extrusion").GetProperty("unit").GetString().Should().Be("feet");
        saved.GetProperty("extrusion").GetProperty("defaultHeight").GetDouble().Should().Be(3);
        (await ServedHeightFieldAsync(client)).Should().Be("population");

        using var clear = await client.PutJsonAsync(Route, """{"clearExtrusion":true}""");

        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.ReadDataAsync(Route)).GetProperty("extrusion").ValueKind.Should().Be(JsonValueKind.Null);
        (await ServedHeightFieldAsync(client)).Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Symbology_Set_RoundTrips()
    {
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PutJsonAsync(Route, SymbologyBody);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var symbology = (await client.ReadDataAsync(Route)).GetProperty("symbology3D");
        symbology.GetProperty("defaultColor").GetProperty("green").GetInt32().Should().Be(20);
        symbology.GetProperty("defaultOpacity").GetDouble().Should().Be(0.5);
        var rules = symbology.GetProperty("rules").EnumerateArray().ToArray();
        rules.Select(rule => rule.GetProperty("comparison").GetString()).Should().Equal("greaterThan", "equals", "notEquals");
        rules.Select(rule => rule.GetProperty("value").GetString()).Should().Equal("1000.50", "true", "Springfield");
        rules[0].GetProperty("color").GetProperty("red").GetInt32().Should().Be(255);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Symbology_Set_MatchesTheAttributesSceneGenerationReads()
    {
        const int largeCity = 880001;
        const int hiddenCity = 880002;
        const int springfield = 880003;
        await _fixture.Postgres.ExecuteAsync($$"""
            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                ({{largeCity}}, 0, ST_GeomFromText('POINT(0 0)', 4326), '{"population":2000,"notes":"false","name":"Springfield"}'),
                ({{hiddenCity}}, 0, ST_GeomFromText('POINT(1 1)', 4326), '{"population":10,"notes":"true","name":"Springfield"}'),
                ({{springfield}}, 0, ST_GeomFromText('POINT(2 2)', 4326), '{"population":10,"notes":"false","name":"Springfield"}')
            ON CONFLICT (objectid) DO NOTHING;
            """, _fixture.CurrentSchema!);
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PutJsonAsync(Route, SymbologyBody);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var generated = await ResolveGeneratedSymbologyAsync();
        generated[largeCity].Should().Be(new ResolvedSymbology(new Symbology3DColor(255, 0, 0), 0.8, true));
        generated[hiddenCity].Visible.Should().BeFalse();
        generated[springfield].Should().Be(new ResolvedSymbology(new Symbology3DColor(10, 20, 30), 0.5, true));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_OneSection_KeepsTheOther()
    {
        using var client = _fixture.CreateAdminClient();
        using var extrusion = await client.PutJsonAsync(Route, ValidBody);
        using var symbology = await client.PutJsonAsync(Route, SymbologyBody);

        (await client.ReadDataAsync(Route)).GetProperty("extrusion").GetProperty("heightField").GetString().Should().Be("population");

        using var clear = await client.PutJsonAsync(Route, """{"clearSymbology3D":true}""");

        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await client.ReadDataAsync(Route);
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
    [InlineData("""{"extrusion":{"heightField":"population","defaultHeight":1000000}}""", "EXTRUSION_DEFAULT_HEIGHT_OUT_OF_RANGE")]
    [InlineData("""{"extrusion":{"heightField":"population","defaultHeight":1e999}}""", "EXTRUSION_DEFAULT_HEIGHT_OUT_OF_RANGE")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"name","comparison":"greaterThan","value":"a"}]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"population","comparison":"lessThan","value":"many"}]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"defaultOpacity":1.5}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"defaultColor":{"red":256,"green":0,"blue":0}}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"missing"}]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"value":1}]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"is_capital","value":true}]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"created_date","value":"2026-01-01"}]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[null]}}""", "SYMBOLOGY3D_INVALID")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"population","comparison":"like"}]}}""", "SYMBOLOGY3D_INVALID")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_InvalidSection_Returns422WithItsCodeAndStoresNothing(string body, string expectedCode)
    {
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await client.PutJsonAsync(Route, body);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("code").GetString().Should().Be(expectedCode);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_RuleOnHiddenField_Returns422()
    {
        _host.UpdateGraph(static graph => graph with
        {
            Resources = [.. graph.Resources.Select(static resource => resource with
            {
                SchemaFields = [.. resource.SchemaFields.Select(static field => field with { Hidden = field.Hidden || field.Name == "population" })]
            })]
        });
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PutJsonAsync(Route, SymbologyBody);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var problem = await response.Content.ReadAsStringAsync();
        problem.Should().Contain("SYMBOLOGY3D_INVALID").And.Contain("population");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_HeightFieldHidden_Returns422()
    {
        _host.UpdateGraph(static graph => graph with
        {
            Resources = [.. graph.Resources.Select(static resource => resource with
            {
                SchemaFields = [.. resource.SchemaFields.Select(static field => field with { Hidden = field.Hidden || field.Name == "population" })]
            })]
        });
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PutJsonAsync(Route, ValidBody);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("code").GetString().Should().Be("EXTRUSION_HEIGHT_FIELD_HIDDEN");
    }

    [IntegrationTheory]
    [InlineData(AdminLayerAuthoringEndpoints.MaxSymbologyRules, 1, HttpStatusCode.OK)]
    [InlineData(AdminLayerAuthoringEndpoints.MaxSymbologyRules + 1, 1, HttpStatusCode.UnprocessableEntity)]
    [InlineData(1, AdminLayerAuthoringEndpoints.MaxSymbologyRuleTextLength, HttpStatusCode.OK)]
    [InlineData(1, AdminLayerAuthoringEndpoints.MaxSymbologyRuleTextLength + 1, HttpStatusCode.UnprocessableEntity)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Symbology_RuleCountAndValueLength_AreLimited(int ruleCount, int valueLength, HttpStatusCode expected)
    {
        var rule = JsonSerializer.Serialize(new { attribute = "name", value = new string('a', valueLength) });
        var rules = string.Join(',', Enumerable.Repeat(rule, ruleCount));
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PutJsonAsync(Route, $$$"""{"symbology3D":{"rules":[{{{rules}}}]}}""");

        response.StatusCode.Should().Be(expected);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_ManyInvalidRules_ReportsOnlyTheFirstErrors()
    {
        var rules = string.Join(',', Enumerable.Range(0, 50).Select(static index => $$"""{"attribute":"missing_{{index}}"}"""));
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PutJsonAsync(Route, $$$"""{"symbology3D":{"rules":[{{{rules}}}]}}""");

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("missing_9").And.NotContain("missing_10");
    }

    [IntegrationTheory]
    [InlineData("""{"extrusion":{"heightField":"population"},"clearExtrusion":true}""")]
    [InlineData("""{"symbology3D":{"defaultOpacity":1},"clearSymbology3D":true}""")]
    [InlineData("""{"symbology3D":{"rules":[{"attribute":"population","value":{"a":1}}]}}""")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    public async Task Update_MalformedRequest_Returns400AndStoresNothing(string body)
    {
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await client.PutJsonAsync(Route, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
    }

    private async Task<Dictionary<long, ResolvedSymbology>> ResolveGeneratedSymbologyAsync()
    {
        var resource = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[0];
        var resolved = new Dictionary<long, ResolvedSymbology>();
        await foreach (var feature in _fixture.GetService<ISceneFeatureSource>()
            .StreamAsync(new SceneSourceLayer(resource, 0), []))
        {
            resolved[feature.Id] = Symbology3DResolver.Resolve(resource.Symbology3D, feature.Attributes);
        }

        return resolved;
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
}
