// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.OData.Models;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Core.Features.Licensing.Domain;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataCrudEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Community);
    private const int TestLayerId = 0;

    public async Task InitializeAsync()
    {
        // All segments are relative literal path fragments (not user input), so none can be
        // rooted and silently drop earlier arguments.
        _fixture.UseSeed(Path.Join("tests", "seed", "odata.yaml"));
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    public async Task CreateFeature_WithValidPayload_ReturnsCreated()
    {
        var request = new ODataFeatureRequest
        {
            Attributes = new Dictionary<string, object?>
            {
                ["name"] = "New City",
                ["population"] = 123456L
            }
        };

        var json = JsonSerializer.Serialize(request, ODataJsonContext.Default.ODataFeatureRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/odata/Layers({TestLayerId})/Features",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);
        var created = document.RootElement;
        created.GetProperty("ObjectId").GetInt64().Should().BeGreaterThan(0);
        created.GetProperty("LayerId").GetInt32().Should().Be(TestLayerId);
        var createdAttributes = ODataTestHelpers.ParseAttributes(created);
        createdAttributes.GetProperty("name").GetString().Should().Be("New City");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /odata/Features")]
    public async Task CreateFeature_WithLayerIdInPayload_ReturnsCreated()
    {
        var payload = new Dictionary<string, object?>
        {
            ["LayerId"] = TestLayerId,
            ["Attributes"] = new Dictionary<string, object?>
            {
                ["name"] = "New City"
            }
        };

        var json = JsonSerializer.Serialize(payload, ODataJsonContext.Default.DictionaryStringObject);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/odata/Features",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);
        var created = document.RootElement;
        created.GetProperty("ObjectId").GetInt64().Should().BeGreaterThan(0);
        created.GetProperty("LayerId").GetInt32().Should().Be(TestLayerId);
        var createdAttributes = ODataTestHelpers.ParseAttributes(created);
        createdAttributes.GetProperty("name").GetString().Should().Be("New City");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    public async Task CreateFeature_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        using var content = new StringContent("""{"Attributes":{"name":"Bad Type"}}""", Encoding.UTF8, "text/plain");
        var response = await _fixture.Client.PostAsync(
            $"/odata/Layers({TestLayerId})/Features",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    public async Task UpdateFeature_WithValidPayload_ReturnsUpdatedFeature()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");

        var request = new ODataFeatureRequest
        {
            Attributes = new Dictionary<string, object?>
            {
                ["name"] = "Updated City"
            }
        };

        var json = JsonSerializer.Serialize(request, ODataJsonContext.Default.ODataFeatureRequest);
        using var message = new HttpRequestMessage(new HttpMethod("PATCH"), $"/odata/Features({TestLayerId},{existingId})")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        var response = await _fixture.Client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);
        var updated = document.RootElement;
        updated.GetProperty("ObjectId").GetInt64().Should().Be(existingId);
        var updatedAttributes = ODataTestHelpers.ParseAttributes(updated);
        updatedAttributes.GetProperty("name").GetString().Should().Be("Updated City");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    public async Task UpdateFeature_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");
        using var message = new HttpRequestMessage(
            new HttpMethod("PATCH"),
            $"/odata/Features({TestLayerId},{existingId})")
        {
            Content = new StringContent("""{"Attributes":{"name":"Bad Type"}}""", Encoding.UTF8, "text/plain")
        };

        var response = await _fixture.Client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /odata/Layers({layerId})/Features({objectId})")]
    public async Task ReplaceFeature_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");
        using var message = new HttpRequestMessage(
            HttpMethod.Put,
            $"/odata/Layers({TestLayerId})/Features({existingId})")
        {
            Content = new StringContent("""{"Attributes":{"name":"Bad Type"}}""", Encoding.UTF8, "text/plain")
        };

        var response = await _fixture.Client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTheory]
    [InlineData("""{"@type":"#Honua.Feature","name":"Annotated","created_date":"2026-01-31","created_date@type":"#Date","@my.term":"note"}""")]
    [InlineData("""{"Attributes":{"name":"Annotated","created_date":"2026-01-31","created_date@odata.type":"#Date","name@my.term":1}}""")]
    [Operation(Operations.Create)]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    public async Task CreateFeature_WithAnnotations_IgnoresThem(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.PostAsync($"/odata/Layers({TestLayerId})/Features", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    public async Task UpdateFeature_WithNamedKeys_ReturnsUpdatedFeature()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");

        var request = new ODataFeatureRequest
        {
            Attributes = new Dictionary<string, object?>
            {
                ["name"] = "Updated City"
            }
        };

        var json = JsonSerializer.Serialize(request, ODataJsonContext.Default.ODataFeatureRequest);
        using var message = new HttpRequestMessage(new HttpMethod("PATCH"), $"/odata/Features(LayerId={TestLayerId},ObjectId={existingId})")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        var response = await _fixture.Client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);
        var updated = document.RootElement;
        updated.GetProperty("ObjectId").GetInt64().Should().Be(existingId);
        var updatedAttributes = ODataTestHelpers.ParseAttributes(updated);
        updatedAttributes.GetProperty("name").GetString().Should().Be("Updated City");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /odata/Layers({layerId})/Features({objectId})")]
    public async Task UpdateFeature_WithLayerPath_ReturnsUpdatedFeature()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");

        var request = new ODataFeatureRequest
        {
            Attributes = new Dictionary<string, object?>
            {
                ["name"] = "Updated City"
            }
        };

        var json = JsonSerializer.Serialize(request, ODataJsonContext.Default.ODataFeatureRequest);
        using var message = new HttpRequestMessage(new HttpMethod("PATCH"), $"/odata/Layers({TestLayerId})/Features({existingId})")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        var response = await _fixture.Client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);
        var updated = document.RootElement;
        updated.GetProperty("ObjectId").GetInt64().Should().Be(existingId);
        var updatedAttributes = ODataTestHelpers.ParseAttributes(updated);
        updatedAttributes.GetProperty("name").GetString().Should().Be("Updated City");
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    public async Task DeleteFeature_WithValidId_ReturnsNoContent()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Delete Me");

        var response = await _fixture.Client.DeleteAsync(
            $"/odata/Features(LayerId={TestLayerId},ObjectId={existingId})");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var readBack = await _fixture.Client.GetAsync(
            $"/odata/Features(LayerId={TestLayerId},ObjectId={existingId})");
        readBack.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

}
