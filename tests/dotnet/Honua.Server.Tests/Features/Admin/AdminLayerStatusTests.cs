// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminLayerStatusTests
    : IClassFixture<AdminLayerConfigurationHost>, IAsyncLifetime
{
    private const string Route = "/api/v1/admin/metadata/layers/0/status";
    private const string ValidBody = """{"lifecycle":"draft"}""";

    private readonly AdminLayerConfigurationHost _host;
    private readonly WebAppFixture _fixture;

    public AdminLayerStatusTests(AdminLayerConfigurationHost host)
    {
        _host = host;
        _fixture = host.Application;
    }

    public Task InitializeAsync() => _host.RestoreSeededStateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [IntegrationTheory]
    [InlineData("active", true)]
    [InlineData("deprecated", true)]
    [InlineData("draft", false)]
    [InlineData("retired", false)]
    [InlineData("archived", false)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /odata/Layers({layerId})")]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [Endpoint("GET /wfs")]
    public async Task Lifecycle_Set_RoundTripsAndDecidesWhetherTheLayerIsServed(string lifecycle, bool served)
    {
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PutJsonAsync(Route, $$"""{"lifecycle":"{{lifecycle}}"}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await client.ReadDataAsync(Route);
        saved.GetProperty("storageLayerId").GetInt32().Should().Be(0);
        saved.GetProperty("lifecycle").GetString().Should().Be(lifecycle);
        foreach (var path in ServedLayerPaths)
        {
            (await IsServedAsync(client, path)).Should().Be(served, path);
        }
        foreach (var path in CapabilitiesPaths)
        {
            (await client.GetStringAsync(path)).Contains(">Test Layer<", StringComparison.Ordinal).Should().Be(served, path);
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    public async Task Lifecycle_DraftThenActive_ServesTheLayerAgain()
    {
        using var client = _fixture.CreateAdminClient();
        using var draft = await client.PutJsonAsync(Route, ValidBody);
        (await IsServedAsync(client, ServedLayerPaths[0])).Should().BeFalse();

        using var active = await client.PutJsonAsync(Route, """{"lifecycle":"active"}""");

        active.StatusCode.Should().Be(HttpStatusCode.OK);
        (await IsServedAsync(client, ServedLayerPaths[0])).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    public async Task Lifecycle_ActiveWithARelationshipIdAnotherLayerUses_IsRefusedWith400()
    {
        using var client = _fixture.CreateAdminClient();
        using var draft = await client.PutJsonAsync(Route, ValidBody);
        _host.UpdateGraph(static graph => graph with
        {
            Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id switch
            {
                "res-layer-0" => resource with { Relationships = [RelationshipZeroTo("res-layer-1")] },
                "res-layer-1" => resource with { Relationships = [RelationshipZeroTo("res-layer-2")] },
                _ => resource
            })]
        });

        using var active = await client.PutJsonAsync(Route, """{"lifecycle":"active"}""");

        active.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await active.Content.ReadAsStringAsync()).Should().Contain("GeoServices relationship id 0").And.Contain("1 is free");
        (await IsServedAsync(client, ServedLayerPaths[0])).Should().BeFalse();
    }

    private static MetadataV2Relationship RelationshipZeroTo(string relatedResourceId) => new()
    {
        Id = $"to-{relatedResourceId}",
        Name = $"To {relatedResourceId}",
        RelatedResourceId = relatedResourceId,
        Role = "origin",
        OriginField = "objectid",
        DestinationField = "objectid",
        GeoServicesRelationshipId = 0
    };

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    public async Task Lifecycle_UnservedResourceSharesTheStorageLayer_ReturnsConflictWithoutMutation()
    {
        _host.UpdateGraph(static graph => graph with
        {
            Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == "res-layer-1"
                ? resource with { Status = resource.Status with { Lifecycle = MetadataV2LifecycleStatus.Draft } }
                : resource)],
            StorageBindings = [.. graph.StorageBindings.Select(binding => binding.ResourceId == "res-layer-1"
                ? binding with { StorageLayerId = 0 }
                : binding)]
        });
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await client.PutJsonAsync(Route, ValidBody);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
        (await IsServedAsync(client, ServedLayerPaths[0])).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("GET /api/v1/console/content/{id}")]
    public async Task State_SetAlone_ShowsInConsoleContentAndKeepsTheLayerServed()
    {
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PutJsonAsync(Route, """{"state":"degraded"}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await client.ReadDataAsync(Route);
        saved.GetProperty("state").GetString().Should().Be("degraded");
        saved.GetProperty("lifecycle").GetString().Should().Be("active");
        (await IsServedAsync(client, ServedLayerPaths[0])).Should().BeTrue();
        var publication = _fixture.GetCurrentV2GraphSnapshot().PublicationsForStorageLayer(0).First();
        using var content = await client.GetAsync($"/api/v1/console/content/{Uri.EscapeDataString(publication.Metadata.Id)}");
        content.StatusCode.Should().Be(HttpStatusCode.OK);
        (await content.Content.ReadAsStringAsync()).Should().Contain("\"operationalState\":\"degraded\"");
    }

    [IntegrationTheory]
    [InlineData("{}")]
    [InlineData("""{"lifecycle":"unknown"}""")]
    [InlineData("""{"lifecycle":"published"}""")]
    [InlineData("""{"lifecycle":"draft","state":"broken"}""")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    public async Task Update_InvalidStatus_Returns400AndStoresNothing(string body)
    {
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await client.PutJsonAsync(Route, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
    }

    private static readonly string[] ServedLayerPaths =
    [
        "/rest/services/test/FeatureServer/0?f=json",
        "/rest/services/test/MapServer/0?f=json",
        "/ogc/features/collections/0",
        "/ogc/features/collections/res-layer-0",
        "/ogc/features/collections/Test%20Layer",
        "/odata/Layers(0)",
        "/tiles/0/tile.json",
    ];

    private static readonly string[] CapabilitiesPaths =
    [
        "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetCapabilities",
        "/rest/services/test/MapServer/WMS?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities",
    ];

    // GeoServices reports a missing layer as an error object in a 200 response.
    private static async Task<bool> IsServedAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (response.StatusCode == HttpStatusCode.OK && !document.RootElement.TryGetProperty("error", out _))
        {
            return true;
        }

        var missing = response.StatusCode == HttpStatusCode.NotFound
            || document.RootElement.GetProperty("error").GetProperty("code").GetInt32() == 404;
        missing.Should().BeTrue($"{path} answered {response.StatusCode}");
        return false;
    }
}
