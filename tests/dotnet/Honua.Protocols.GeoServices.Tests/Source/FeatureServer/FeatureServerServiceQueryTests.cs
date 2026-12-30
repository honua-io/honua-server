// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Honua.TestKit;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerServiceQueryTests : IClassFixture<WebAppFixture>
{
    private readonly WebAppFixture _fixture;

    public FeatureServerServiceQueryTests(WebAppFixture fixture)
    {
        _fixture = fixture;
    }

    [IntegrationTheory]
    [InlineData(null, true)]
    [InlineData("tenant-a", true)]
    [InlineData("another-tenant", false)]
    [Operation(Operations.Security)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_PublicationTenant_FiltersBeforeLayerSelection(string? publicationTenant, bool visible)
    {
        await using var fixture = new WebAppFixture().WithTestLicense(Honua.Core.Features.Licensing.Domain.HonuaEdition.Pro);
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("tenant-a");
        fixture.ReplaceService(tenant);
        await fixture.InitializeAsync();
        var snapshot = fixture.GetCurrentV2GraphSnapshot();
        var serviceIds = snapshot.Graph.Services.Where(service => service.Metadata.Name == WebAppFixture.TestServiceId)
            .Select(service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        serviceIds.Should().NotBeEmpty();
        var provider = (TestMetadataV2GraphProvider)fixture.GetService<IMetadataV2GraphProvider>();
        var publications = snapshot.Graph.Publications.Select(publication =>
            serviceIds.Contains(publication.ServiceId) && publication.LayerIndex == WebAppFixture.TestLayerId
                ? publication with { Metadata = publication.Metadata with { Tenant = publicationTenant } }
                : publication).ToArray();
        provider.SetGraph(snapshot.Graph with { Revision = snapshot.Graph.Revision + 1, Publications = publications }, schema: fixture.CurrentSchema);
        fixture.GetService<IMetadataV2GraphProvider>().Should().BeSameAs(provider);
        fixture.GetCurrentV2GraphSnapshot().Graph.Publications
            .Where(publication => serviceIds.Contains(publication.ServiceId) && publication.LayerIndex == WebAppFixture.TestLayerId)
            .Should().NotBeEmpty().And.OnlyContain(publication => publication.Metadata.Tenant == publicationTenant);
        tenant.ClearReceivedCalls();
        try
        {
            using var response = await fixture.Client.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1=1&f=json");
            var body = await response.Content.ReadAsStringAsync();
            _ = tenant.Received().TenantId;
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("layers", out var layers))
            {
                visible.Should().BeFalse(body);
                document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().BeOneOf(403, 404);
                return;
            }
            var layerIds = layers.EnumerateArray().Select(layer => layer.GetProperty("id").GetInt32()).ToArray();
            layerIds.Contains(WebAppFixture.TestLayerId).Should().Be(visible);
        }
        finally
        {
            provider.SetGraph(snapshot.Graph with { Revision = snapshot.Graph.Revision + 2 }, schema: fixture.CurrentSchema);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_Get_ReturnsPerLayerResults()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1=1&f=json");
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, "response body was {0}", content);

        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        root.TryGetProperty("layers", out var layers).Should().BeTrue();
        layers.ValueKind.Should().Be(JsonValueKind.Array);
        layers.GetArrayLength().Should().BeGreaterThan(0);

        layers.EnumerateArray()
            .Select(layer => layer.GetProperty("id").GetInt32())
            .Should()
            .Contain(WebAppFixture.TestLayerId);

        var firstLayer = layers[0];
        firstLayer.TryGetProperty("features", out var features).Should().BeTrue();
        features.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_Get_WithLayerDefs_AppliesPerLayerWhere()
    {
        var layerDefs = Uri.EscapeDataString($"{{\"{WebAppFixture.TestLayerId}\":\"1=0\"}}");
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1=1&f=json&layerDefs={layerDefs}");
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, "response body was {0}", content);

        using var document = JsonDocument.Parse(content);
        var targetLayer = document.RootElement
            .GetProperty("layers")
            .EnumerateArray()
            .Single(layer => layer.GetProperty("id").GetInt32() == WebAppFixture.TestLayerId);

        targetLayer.GetProperty("features").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_Get_NullLayerDefsEntry_KeepsObjectIdWhere()
    {
        var layerId = WebAppFixture.TestLayerId;
        var where = Uri.EscapeDataString("OBJECTID=1");
        var whereOnly = await CountLayerFeaturesAsync($"where={where}&f=json");
        var nullEntry = Uri.EscapeDataString($"{{\"{layerId}\":null}}");
        var withNull = await CountLayerFeaturesAsync($"where={where}&f=json&layerDefs={nullEntry}");
        var blankEntry = Uri.EscapeDataString($"{{\"{layerId}\":\"\"}}");
        var withBlank = await CountLayerFeaturesAsync($"where={where}&f=json&layerDefs={blankEntry}");
        var all = await CountLayerFeaturesAsync("where=1%3D1&f=json");

        withNull.Should().Be(whereOnly);
        withBlank.Should().Be(whereOnly);
        all.Should().BeGreaterThan(0);
        if (whereOnly < all)
        {
            withNull.Should().BeLessThan(all);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_Get_LayerDefs_AndCombinesBothPredicates()
    {
        var layerId = WebAppFixture.TestLayerId;
        var ids = await ReadSampleObjectIdsAsync();
        ids.Count.Should().BeGreaterThan(0);
        var id = ids[0];

        var whereOnly = await CountLayerFeaturesAsync($"where={Uri.EscapeDataString($"OBJECTID={id}")}&f=json");
        whereOnly.Should().BeGreaterThan(0);

        var contradictory = Uri.EscapeDataString($"{{\"{layerId}\":\"OBJECTID={id}\"}}");
        var both = await CountLayerFeaturesAsync(
            $"where={Uri.EscapeDataString("1=0")}&f=json&layerDefs={contradictory}");
        both.Should().Be(0);

        if (ids.Count > 1)
        {
            var other = ids[1];
            var otherDefs = Uri.EscapeDataString($"{{\"{layerId}\":\"OBJECTID={other}\"}}");
            var intersection = await CountLayerFeaturesAsync(
                $"where={Uri.EscapeDataString($"OBJECTID={id}")}&f=json&layerDefs={otherDefs}");
            var otherOnly = await CountLayerFeaturesAsync($"where={Uri.EscapeDataString($"OBJECTID={other}")}&f=json");

            intersection.Should().Be(0);
            otherOnly.Should().BeGreaterThan(0);
        }
    }

    private async Task<int> CountLayerFeaturesAsync(string query)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?{query}");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "response body was {0}", content);

        using var document = JsonDocument.Parse(content);
        return document.RootElement
            .GetProperty("layers")
            .EnumerateArray()
            .Single(layer => layer.GetProperty("id").GetInt32() == WebAppFixture.TestLayerId)
            .GetProperty("features")
            .GetArrayLength();
    }

    private async Task<IReadOnlyList<long>> ReadSampleObjectIdsAsync()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1%3D1&outFields=objectid&resultRecordCount=2&f=json");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "response body was {0}", content);

        using var document = JsonDocument.Parse(content);
        var features = document.RootElement
            .GetProperty("layers")
            .EnumerateArray()
            .Single(layer => layer.GetProperty("id").GetInt32() == WebAppFixture.TestLayerId)
            .GetProperty("features");

        var ids = new List<long>();
        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("attributes", out var attributes))
            {
                continue;
            }

            foreach (var property in attributes.EnumerateObject())
            {
                if (property.Name.Equals("objectid", StringComparison.OrdinalIgnoreCase)
                    && property.Value.TryGetInt64(out var id))
                {
                    ids.Add(id);
                    break;
                }
            }
        }

        return ids;
    }

    // Accept GET and POST for service-level query; clients POST large
    // layerDefs and layers arrays.
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_Post_ReturnsPerLayerResults()
    {
        using var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("where", "1=1"),
            new KeyValuePair<string, string>("f", "json")
        });

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query", form);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, "response body was {0}", content);

        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("layers", out var layers).Should().BeTrue();
        layers.ValueKind.Should().Be(JsonValueKind.Array);
        layers.EnumerateArray()
            .Select(layer => layer.GetProperty("id").GetInt32())
            .Should()
            .Contain(WebAppFixture.TestLayerId);
    }

    // POST layerDefs (which can exceed URL limits) must apply per-layer.
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_Post_WithLayerDefs_AppliesPerLayerWhere()
    {
        using var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("where", "1=1"),
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("layerDefs", $"{{\"{WebAppFixture.TestLayerId}\":\"1=0\"}}")
        });

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query", form);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, "response body was {0}", content);

        using var document = JsonDocument.Parse(content);
        var targetLayer = document.RootElement
            .GetProperty("layers")
            .EnumerateArray()
            .Single(layer => layer.GetProperty("id").GetInt32() == WebAppFixture.TestLayerId);

        targetLayer.GetProperty("features").GetArrayLength().Should().Be(0);
    }

    // Service-level queryDomains must accept POST (FeatureServer).
    [IntegrationTest]
    [Operation(Operations.QueryDomains)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/queryDomains")]
    public async Task ServiceQueryDomains_Post_ReturnsDomains()
    {
        using var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("f", "json")
        });

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/queryDomains", form);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, "response body was {0}", content);

        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("domains", out var domains).Should().BeTrue();
        domains.ValueKind.Should().Be(JsonValueKind.Array);
    }

    // The service-level /FeatureServer/query endpoint returns JSON
    // ServiceQueryResponse only. Reject f=geojson at its outer format guard
    // before entering the per-layer loop.
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_WithGeoJsonFormat_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1=1&f=geojson");

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_WithJsonFormat_ReturnsOk()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1=1&f=json");
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, "f=json must be accepted for service queries; body: {0}", content);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_WithQuantizationParameters_EmitsTransformAndIntegerCoordinates()
    {
        var quantization = Uri.EscapeDataString(
            """{"mode":"view","originPosition":"upperLeft","tolerance":0.001,"extent":{"xmin":-122.7,"ymin":37.3,"xmax":-121.9,"ymax":37.8}}""");
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?layers={WebAppFixture.TestLayerId}&f=json&where=1%3D1&quantizationParameters={quantization}");
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var document = JsonDocument.Parse(content);
        var layer = document.RootElement.GetProperty("layers").EnumerateArray()
            .Single(item => item.GetProperty("id").GetInt32() == WebAppFixture.TestLayerId);
        layer.TryGetProperty("transform", out var transform).Should().BeTrue(content);
        transform.GetProperty("originPosition").GetString().Should().Be("upperLeft");
        transform.GetProperty("scale").EnumerateArray().Select(v => v.GetDouble()).Should().Equal(0.001, 0.001);
        transform.GetProperty("translate").EnumerateArray().Select(v => v.GetDouble()).Should().Equal(-122.7, 37.8);

        var geometry = layer.GetProperty("features")[0].GetProperty("geometry");
        var x = geometry.GetProperty("x").GetDouble();
        var y = geometry.GetProperty("y").GetDouble();
        Math.Floor(x).Should().Be(x);
        Math.Floor(y).Should().Be(y);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_WithMalformedQuantizationParameters_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?layers={WebAppFixture.TestLayerId}&f=json&where=1%3D1&quantizationParameters=not-json");

        await response.AssertGeoServicesErrorAsync(400);
    }
}
