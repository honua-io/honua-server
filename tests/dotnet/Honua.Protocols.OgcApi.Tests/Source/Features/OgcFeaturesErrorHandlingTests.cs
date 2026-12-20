// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed class OgcFeaturesErrorHandlingTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Protocol(TestProtocols.OgcApiFeatures)]
[Collection("Database")]
public class OgcFeaturesErrorHandlingTests : IClassFixture<OgcFeaturesErrorHandlingTestsFixture>
{
    private readonly WebAppFixture _fixture;

    public OgcFeaturesErrorHandlingTests(OgcFeaturesErrorHandlingTestsFixture fixture)
    {
        _fixture = fixture.App;
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task GetCollection_NonExistentCollection_ReturnsStandardizedErrorFormat()
    {
        // Act - Request non-existent collection
        var response = await _fixture.Client.GetAsync("/ogc/features/collections/non-existent");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);

        problem.GetProperty("type").GetString().Should().NotBeNullOrEmpty();
        problem.GetProperty("title").GetString().Should().Be("Not Found");
        problem.GetProperty("status").GetInt32().Should().Be(404);
        problem.GetProperty("detail").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/queryables")]
    public async Task GetQueryables_NonExistentCollection_ReturnsStandardizedErrorFormat()
    {
        // Act
        var response = await _fixture.Client.GetAsync("/ogc/features/collections/non-existent/queryables");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);

        problem.GetProperty("title").GetString().Should().Be("Not Found");
        problem.GetProperty("status").GetInt32().Should().Be(404);
        problem.GetProperty("detail").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_NonExistentCollection_ReturnsStandardizedErrorFormat()
    {
        // Act
        var response = await _fixture.Client.GetAsync("/ogc/features/collections/non-existent/items");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);

        problem.GetProperty("title").GetString().Should().Be("Not Found");
        problem.GetProperty("status").GetInt32().Should().Be(404);
        problem.GetProperty("detail").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_NonExistentFeature_ReturnsStandardizedErrorFormat()
    {
        // Act - Use valid collection but non-existent feature
        var response = await _fixture.Client.GetAsync("/ogc/features/collections/0/items/non-existent");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);

        problem.GetProperty("title").GetString().Should().Be("Not Found");
        problem.GetProperty("status").GetInt32().Should().Be(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_FeatureIdWithInvalidEscapedSequence_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync("/ogc/features/collections/0/items/%25E0%25A4%25A");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);
        problem.GetProperty("title").GetString().Should().Be("Not Found");
        problem.GetProperty("status").GetInt32().Should().Be(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_FeatureIdWithEncodedPercent_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync("/ogc/features/collections/0/items/%25");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);
        problem.GetProperty("title").GetString().Should().Be("Not Found");
        problem.GetProperty("status").GetInt32().Should().Be(404);
    }

    [IntegrationTheory]
    [InlineData("properties=name", "properties")]
    [InlineData("f=json&properties=name", "properties")]
    [InlineData("limit=1", "limit")]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_UnsupportedQueryParameter_ReturnsBadRequestNamingTheParameter(string query, string parameter)
    {
        var response = await _fixture.Client.GetAsync($"/ogc/features/collections/0/items/1?{query}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        var problem = JsonSerializer.Deserialize<JsonElement>(content);
        problem.GetProperty("status").GetInt32().Should().Be(400);
        problem.GetProperty("detail").GetString().Should().Contain(parameter);
    }

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("?f=json")]
    [InlineData("?f=json&crs=http://www.opengis.net/def/crs/OGC/1.3/CRS84")]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_SupportedQueryParameters_ReturnsFeature(string query)
    {
        var response = await _fixture.Client.GetAsync($"/ogc/features/collections/0/items/1{query}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        JsonSerializer.Deserialize<JsonElement>(content).GetProperty("properties").EnumerateObject().Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_NonExistentFeatureWithUnsupportedQueryParameter_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync("/ogc/features/collections/0/items/non-existent?properties=name");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_InvalidRequest_ReturnsStandardizedErrorFormat()
    {
        // Arrange - Invalid GeoJSON payload
        var invalidPayload = "{ \"invalid\": \"json\" }";
        using var content = new StringContent(invalidPayload, System.Text.Encoding.UTF8, "application/geo+json");

        // Act
        var response = await _fixture.Client.PostAsync("/ogc/features/collections/0/items", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var responseContent = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(responseContent);

        problem.GetProperty("title").GetString().Should().Be("Bad Request");
        problem.GetProperty("status").GetInt32().Should().Be(400);
        problem.GetProperty("detail").GetString().Should().Be("GeoJSON payload must include a 'type' member.");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_InvalidRequest_ReturnsStandardizedErrorFormat()
    {
        // Arrange - Invalid GeoJSON payload
        var existingId = await _fixture.InsertFeatureAsync(0, "Invalid Update Target");
        var invalidPayload = "{ \"invalid\": \"json\" }";
        using var content = new StringContent(invalidPayload, System.Text.Encoding.UTF8, "application/geo+json");

        // Act
        var response = await _fixture.Client.PutAsync($"/ogc/features/collections/0/items/{existingId}", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var responseContent = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(responseContent);

        problem.GetProperty("title").GetString().Should().Be("Bad Request");
        problem.GetProperty("status").GetInt32().Should().Be(400);
        problem.GetProperty("detail").GetString().Should().Be("GeoJSON payload must include a 'type' member.");
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task DeleteFeature_NonExistentFeature_ReturnsStandardizedErrorFormat()
    {
        // Act
        var response = await _fixture.Client.DeleteAsync("/ogc/features/collections/0/items/non-existent");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);

        problem.GetProperty("title").GetString().Should().Be("Not Found");
        problem.GetProperty("status").GetInt32().Should().Be(404);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task OgcFeaturesErrors_UseProblemDetails_WhileFeatureServerUsesGeoServices()
    {
        // Act - Get error from OGC API Features endpoint
        var ogcResponse = await _fixture.Client.GetAsync("/ogc/features/collections/non-existent");

        // Act - Get error from FeatureServer endpoint for comparison
        var fsResponse = await _fixture.Client.GetAsync("/rest/services/non-existent/FeatureServer");

        // Assert - OGC uses RFC 7807 (real 404), FeatureServer uses the GeoServices
        // contract: HTTP 200 + {"error":{"code":404}}.
        ogcResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await fsResponse.AssertGeoServicesErrorAsync(404);

        var ogcContent = await ogcResponse.Content.ReadAsStringAsync();
        var fsContent = await fsResponse.Content.ReadAsStringAsync();

        var ogcProblem = JsonSerializer.Deserialize<JsonElement>(ogcContent);
        var fsError = JsonSerializer.Deserialize<ApiErrorResponse>(fsContent);

        ogcProblem.GetProperty("type").GetString().Should().NotBeNullOrEmpty();
        ogcProblem.GetProperty("status").GetInt32().Should().Be(404);

        fsError.Should().NotBeNull();

        fsError!.Error.Code.Should().Be(404);
        fsError.Error.Message.Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task OgcFeaturesErrors_IncludeCorrelationId_ForRequestTracing()
    {
        // Act
        var response = await _fixture.Client.GetAsync("/ogc/features/collections/non-existent");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Should include correlation ID header for request tracing
        response.Headers.Should().ContainKey("X-Correlation-ID");
        var correlationId = response.Headers.GetValues("X-Correlation-ID").First();
        correlationId.Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task OgcFeaturesErrors_NoSensitiveInformationExposed_InErrorMessages()
    {
        var clampedResponse = await _fixture.Client.GetAsync("/ogc/features/collections/0/items?limit=999999999");
        clampedResponse.StatusCode.Should().Be(HttpStatusCode.OK, "over-maximum limit is clamped per OGC API Features Part 1");
        using (var clampedDoc = JsonDocument.Parse(await clampedResponse.Content.ReadAsStringAsync()))
        {
            clampedDoc.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        }

        var errorResponse = await _fixture.Client.GetAsync("/ogc/features/collections/0/items?filter=INVALID%20(((");
        errorResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        errorResponse.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var content = await errorResponse.Content.ReadAsStringAsync();
        var problem = JsonSerializer.Deserialize<JsonElement>(content);
        content.Should().NotContain("Exception");
        content.Should().NotContain("StackTrace");
        content.Should().NotContain("ConnectionString");
        content.Should().NotContain("Database");
        content.Should().NotContain("Server=");
        problem.GetProperty("title").GetString().Should().NotBeNullOrEmpty();
        problem.GetProperty("detail").GetString().Should().NotBeNullOrEmpty();
    }
}
