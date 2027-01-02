// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Events;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Helpers;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
[Collection("Database")]
public sealed class OgcFeaturesTransactionTests : IClassFixture<OgcFeaturesTransactionTestsFixture>
{
    private readonly WebAppFixture _fixture;
    private const int TestLayerId = 0;

    public OgcFeaturesTransactionTests(OgcFeaturesTransactionTestsFixture fixture)
    {
        _fixture = fixture.App;
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WithValidGeoJson_ReturnsCreated()
    {
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Created Feature"
            }
        };

        var json = JsonSerializer.Serialize(feature, OgcJsonContext.Default.GeoJsonFeature);
        using var content = new StringContent(json, Encoding.UTF8, MediaTypes.GeoJson);
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var responseContent = await response.Content.ReadAsStringAsync();
        var created = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.GeoJsonFeature);
        created.Should().NotBeNull();
        created!.Id.Should().NotBeNull();
        created.Properties.Should().ContainKey("name");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WithValidGeoJson_ReturnsUpdated()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");

        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = existingId,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Updated Feature"
            }
        };

        var json = JsonSerializer.Serialize(feature, OgcJsonContext.Default.GeoJsonFeature);
        using var content = new StringContent(json, Encoding.UTF8, MediaTypes.GeoJson);
        var response = await _fixture.Client.PutAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        var updated = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.GeoJsonFeature);
        updated.Should().NotBeNull();
        updated!.Id.Should().Be(existingId);
        updated.Properties.Should().ContainKey("name");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        using var content = new StringContent("""{"type":"Feature","properties":{"name":"bad type"},"geometry":null}""", Encoding.UTF8, "text/plain");
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");

        using var content = new StringContent("""{"type":"Feature","properties":{"name":"bad type"},"geometry":null}""", Encoding.UTF8, "text/plain");
        var response = await _fixture.Client.PutAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WithMismatchedPayloadId_ReturnsBadRequest()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = existingId + 1,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Mismatched ID"
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(feature, OgcJsonContext.Default.GeoJsonFeature), Encoding.UTF8, MediaTypes.GeoJson);
        var response = await _fixture.Client.PutAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WithGetItemEtagIfMatch_RoundTripsSuccessfully()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");

        var getResponse = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        getResponse.Headers.ETag.Should().NotBeNull();

        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = existingId,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Updated With ETag"
            }
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(feature, OgcJsonContext.Default.GeoJsonFeature),
                Encoding.UTF8,
                MediaTypes.GeoJson)
        };
        request.Headers.TryAddWithoutValidation("If-Match", getResponse.Headers.ETag!.ToString());

        var response = await _fixture.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        var updated = JsonSerializer.Deserialize(body, OgcJsonContext.Default.GeoJsonFeature);
        updated.Should().NotBeNull();
        updated!.Properties["name"]!.ToString().Should().Be("Updated With ETag");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_WithPropertiesOnly_ReturnsUpdatedFeatureAndPreservesGeometry()
    {
        var createFeature = new GeoJsonFeature
        {
            Type = "Feature",
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Patch Original"
            }
        };

        var createJson = JsonSerializer.Serialize(createFeature, OgcJsonContext.Default.GeoJsonFeature);
        using var createContent = new StringContent(createJson, Encoding.UTF8, MediaTypes.GeoJson);
        var createResponse = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items",
            createContent);

        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var createdContent = await createResponse.Content.ReadAsStringAsync();
        var created = JsonSerializer.Deserialize(createdContent, OgcJsonContext.Default.GeoJsonFeature);
        created.Should().NotBeNull();
        created!.Id.Should().NotBeNull();

        var patchJson = """
        {
            "properties": {
                "name": "Patch Updated"
            }
        }
        """;

        using var patchRequest = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/ogc/features/collections/{TestLayerId}/items/{created.Id}")
        {
            Content = new StringContent(patchJson, Encoding.UTF8, "application/merge-patch+json")
        };

        var patchResponse = await _fixture.Client.SendAsync(patchRequest);
        patchResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var patchedContent = await patchResponse.Content.ReadAsStringAsync();
        var patched = JsonSerializer.Deserialize(patchedContent, OgcJsonContext.Default.GeoJsonFeature);
        patched.Should().NotBeNull();
        patched!.Id.Should().Be(created.Id);
        patched.Properties["name"]!.ToString().Should().Be("Patch Updated");
        patched.Geometry.Should().NotBeNull();
    }

    [IntegrationTheory]
    [InlineData("""{"properties":{"name":"b"}}""", "b")]
    [InlineData("""{"properties":{"name":null}}""", null)]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_OneNamedProperty_KeepsEveryDigitOfTheOthers(string patch, string? expectedName)
    {
        const string stored = """{"pin":123456789012345678901234,"beyond_i64":9223372036854775808,"ratio":0.12345678901234567890,"name":"a"}""";
        var featureId = await InsertStoredAttributesAsync(stored);
        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/ogc/features/collections/{TestLayerId}/items/{featureId}")
        {
            Content = new StringContent(patch, Encoding.UTF8, "application/merge-patch+json")
        };

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await ReadStoredAttributeAsync(featureId, "pin")).Should().Be("123456789012345678901234");
        (await ReadStoredAttributeAsync(featureId, "beyond_i64")).Should().Be("9223372036854775808");
        (await ReadStoredAttributeAsync(featureId, "ratio")).Should().Be("0.12345678901234567890");
        (await ReadStoredAttributeAsync(featureId, "name")).Should().Be(expectedName);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_HighPrecisionDecimalAndJsonNumbers_PreservesExactDigits()
    {
        await using var fixture = await CreateExactNumberFixtureAsync();
        var featureId = await InsertStoredAttributesAsync(
            fixture,
            """{"name":"a","amount":"1.000000","details":{"keep":987654321098765432109876}}""");
        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/ogc/features/collections/{TestLayerId}/items/{featureId}")
        {
            Content = new StringContent(
                """{"properties":{"amount":123456789012345678.123456,"details":{"pin":123456789012345678901234,"nested":{"ratio":0.12345678901234567890}}}}""",
                Encoding.UTF8,
                "application/merge-patch+json")
        };

        var response = await fixture.Client.SendAsync(request);
        var patchBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, patchBody);
        AssertExactNumbers(patchBody);

        var getResponse = await fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{featureId}");
        var getBody = await getResponse.Content.ReadAsStringAsync();
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK, getBody);
        AssertExactNumbers(getBody);
    }

    private static async Task<WebAppFixture> CreateExactNumberFixtureAsync()
    {
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Community);
        await fixture.InitializeAsync();
        fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "amount",
            Type = MetadataV2FieldType.Decimal,
            Precision = 24,
            Scale = 6,
            Nullable = true,
            Editable = true
        });
        fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "details",
            Type = MetadataV2FieldType.Json,
            Nullable = true,
            Editable = true
        });
        return fixture;
    }

    private static void AssertExactNumbers(string geoJson)
    {
        using var document = JsonDocument.Parse(geoJson);
        var properties = document.RootElement.GetProperty("properties");
        properties.GetProperty("amount").GetRawText().Should().Be("123456789012345678.123456");
        var details = properties.GetProperty("details");
        details.GetProperty("keep").GetRawText().Should().Be("987654321098765432109876");
        details.GetProperty("pin").GetRawText().Should().Be("123456789012345678901234");
        details.GetProperty("nested").GetProperty("ratio").GetRawText().Should().Be("0.12345678901234567890");
    }

    private Task<long> InsertStoredAttributesAsync(string attributes)
        => InsertStoredAttributesAsync(_fixture, attributes);

    private static async Task<long> InsertStoredAttributesAsync(WebAppFixture fixture, string attributes)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO features (layer_id, attributes) VALUES (@layerId, @attributes::jsonb) RETURNING objectid";
        command.Parameters.AddWithValue("layerId", TestLayerId);
        command.Parameters.AddWithValue("attributes", attributes);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<string?> ReadStoredAttributeAsync(long featureId, string name)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT attributes->>@name FROM features WHERE layer_id = @layerId AND objectid = @featureId";
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("layerId", TestLayerId);
        command.Parameters.AddWithValue("featureId", featureId);
        return await command.ExecuteScalarAsync() as string;
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original");
        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}")
        {
            Content = new StringContent("""{"properties":{"name":"bad type"}}""", Encoding.UTF8, "text/plain")
        };

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_WithGetItemEtagIfMatch_RoundTripsSuccessfully()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Patch Original");

        var getResponse = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        getResponse.Headers.ETag.Should().NotBeNull();

        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}")
        {
            Content = new StringContent(
                """{"properties":{"name":"Patch With ETag"}}""",
                Encoding.UTF8,
                "application/merge-patch+json")
        };
        request.Headers.TryAddWithoutValidation("If-Match", getResponse.Headers.ETag!.ToString());

        var response = await _fixture.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        var patched = JsonSerializer.Deserialize(body, OgcJsonContext.Default.GeoJsonFeature);
        patched.Should().NotBeNull();
        patched!.Properties["name"]!.ToString().Should().Be("Patch With ETag");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_WithInvalidPropertiesShape_ReturnsBadRequest()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Invalid Patch");

        var patchJson = """
        {
            "properties": "not-an-object"
        }
        """;

        using var patchRequest = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}")
        {
            Content = new StringContent(patchJson, Encoding.UTF8, "application/merge-patch+json")
        };

        var response = await _fixture.Client.SendAsync(patchRequest);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task DeleteFeature_WithValidId_ReturnsNoContent()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Delete Me");

        var response = await _fixture.Client.DeleteAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WhenEventPublishFails_ReturnsCreated()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFeatureChangeEventPublisher>(new ThrowingFeatureChangeEventPublisher());
        await fixture.InitializeAsync();

        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Created Despite Publish Failure"
            }
        };

        var json = JsonSerializer.Serialize(feature, OgcJsonContext.Default.GeoJsonFeature);
        using var content = new StringContent(json, Encoding.UTF8, MediaTypes.GeoJson);
        var response = await fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), OgcJsonContext.Default.GeoJsonFeature);
        created.Should().NotBeNull();
        created!.Id.Should().NotBeNull();
        created.Properties["name"]!.ToString().Should().Be("Created Despite Publish Failure");

        var readBack = await fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{created.Id}");
        readBack.StatusCode.Should().Be(HttpStatusCode.OK);
        var persisted = JsonSerializer.Deserialize(await readBack.Content.ReadAsStringAsync(), OgcJsonContext.Default.GeoJsonFeature);
        persisted!.Properties["name"]!.ToString().Should().Be("Created Despite Publish Failure");
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task DeleteFeature_WhenEventPublishFails_ReturnsNoContent()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFeatureChangeEventPublisher>(new ThrowingFeatureChangeEventPublisher());
        await fixture.InitializeAsync();

        var existingId = await fixture.InsertFeatureAsync(TestLayerId, "Delete Despite Publish Failure");

        var response = await fixture.Client.DeleteAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WhenEventPublishFails_ReturnsUpdated()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFeatureChangeEventPublisher>(new ThrowingFeatureChangeEventPublisher());
        await fixture.InitializeAsync();

        var existingId = await fixture.InsertFeatureAsync(TestLayerId, "Original");
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = existingId,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Updated Despite Publish Failure"
            }
        };

        var json = JsonSerializer.Serialize(feature, OgcJsonContext.Default.GeoJsonFeature);
        using var content = new StringContent(json, Encoding.UTF8, MediaTypes.GeoJson);
        var response = await fixture.Client.PutAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), OgcJsonContext.Default.GeoJsonFeature);
        updated!.Properties["name"]!.ToString().Should().Be("Updated Despite Publish Failure");

        var readBack = await fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        readBack.StatusCode.Should().Be(HttpStatusCode.OK);
        var persisted = JsonSerializer.Deserialize(await readBack.Content.ReadAsStringAsync(), OgcJsonContext.Default.GeoJsonFeature);
        persisted!.Properties["name"]!.ToString().Should().Be("Updated Despite Publish Failure");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_WhenEventPublishFails_ReturnsUpdated()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFeatureChangeEventPublisher>(new ThrowingFeatureChangeEventPublisher());
        await fixture.InitializeAsync();

        var existingId = await fixture.InsertFeatureAsync(TestLayerId, "Patch Despite Publish Failure");

        using var patchRequest = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}")
        {
            Content = new StringContent(
                """
                {
                    "properties": {
                        "name": "Patched Despite Publish Failure"
                    }
                }
                """,
                Encoding.UTF8,
                "application/merge-patch+json")
        };

        var response = await fixture.Client.SendAsync(patchRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var patched = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), OgcJsonContext.Default.GeoJsonFeature);
        patched!.Properties["name"]!.ToString().Should().Be("Patched Despite Publish Failure");

        var readBack = await fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        readBack.StatusCode.Should().Be(HttpStatusCode.OK);
        var persisted = JsonSerializer.Deserialize(await readBack.Content.ReadAsStringAsync(), OgcJsonContext.Default.GeoJsonFeature);
        persisted!.Properties["name"]!.ToString().Should().Be("Patched Despite Publish Failure");
    }

    // DELETE with a stale If-Match ETag must return 412 Precondition Failed
    // as required by OGC API Features Part 4 §7.3.

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task DeleteFeature_WithMatchingIfMatch_ReturnsNoContent()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Delete With ETag");

        // GET the feature to obtain its current ETag.
        var getResponse = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        getResponse.Headers.ETag.Should().NotBeNull();
        var etag = getResponse.Headers.ETag!.ToString();

        using var deleteRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        deleteRequest.Headers.TryAddWithoutValidation("If-Match", etag);

        var response = await _fixture.Client.SendAsync(deleteRequest);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task DeleteFeature_WithStaleIfMatch_Returns412()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Delete Stale ETag");

        // GET the feature to capture the original ETag.
        var getResponse = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        getResponse.Headers.ETag.Should().NotBeNull();
        var staleEtag = getResponse.Headers.ETag!.ToString();

        // PUT an update to change the feature (and therefore its ETag).
        var updated = new GeoJsonFeature
        {
            Type = "Feature",
            Id = existingId,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Updated So ETag Changes"
            }
        };

        using var updateContent = new StringContent(
            JsonSerializer.Serialize(updated, OgcJsonContext.Default.GeoJsonFeature),
            Encoding.UTF8,
            MediaTypes.GeoJson);
        var putResponse = await _fixture.Client.PutAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
            updateContent);
        putResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // DELETE with the now-stale ETag.  OGC API Features Part 4 §7.3 requires 412.
        using var deleteRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        deleteRequest.Headers.TryAddWithoutValidation("If-Match", staleEtag);

        var response = await _fixture.Client.SendAsync(deleteRequest);
        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);

        var stillPresent = await _fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        stillPresent.StatusCode.Should().Be(HttpStatusCode.OK);
        var persisted = JsonSerializer.Deserialize(await stillPresent.Content.ReadAsStringAsync(), OgcJsonContext.Default.GeoJsonFeature);
        persisted!.Properties["name"]!.ToString().Should().Be("Updated So ETag Changes");
    }

    [IntegrationTheory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task WriteFeature_WithNonStringType_ReturnsBadRequest(string method)
    {
        var target = $"/ogc/features/collections/{TestLayerId}/items";
        if (method == "PUT")
        {
            target += $"/{await _fixture.InsertFeatureAsync(TestLayerId, "Original")}";
        }

        using var request = new HttpRequestMessage(new HttpMethod(method), target)
        {
            Content = new StringContent("""{"type":5,"geometry":null,"properties":{"name":"x"}}""", Encoding.UTF8, MediaTypes.GeoJson)
        };
        using var response = await _fixture.Client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("must be");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WithNullProperties_ReturnsCreated()
    {
        const string payload = """{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4194,37.7749]},"properties":null}""";
        using var content = new StringContent(payload, Encoding.UTF8, MediaTypes.GeoJson);

        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items",
            content);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);

        var created = JsonSerializer.Deserialize(body, OgcJsonContext.Default.GeoJsonFeature);
        created.Should().NotBeNull();
        created!.Id.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WithNullProperties_ReturnsOk()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Original Before Null Properties");
        const string payload = """{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4194,37.7749]},"properties":null}""";
        using var content = new StringContent(payload, Encoding.UTF8, MediaTypes.GeoJson);

        var response = await _fixture.Client.PutAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
            content);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var updated = JsonSerializer.Deserialize(body, OgcJsonContext.Default.GeoJsonFeature);
        updated.Should().NotBeNull();
        updated!.Id.Should().Be(existingId);
    }

    [IntegrationTheory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ConcurrentUpdate_WithMatchingIfNoneMatch_ReturnsPreconditionFailed(string method)
    {
        Feature? concurrentFeature = null;
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(_ =>
            Task.FromResult(new FeatureEditResult
            {
                UpdateResults = [EditOperationResult.PreconditionFailed(concurrentFeature!.Value.Id) with { PreconditionFailureFeature = concurrentFeature }],
                WasRolledBack = true
            }));
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ReplaceService(writer);
        await fixture.InitializeAsync();

        var existingId = await fixture.InsertFeatureAsync(TestLayerId, "Version1");
        concurrentFeature = Feature.Create(existingId, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Version2"));
        var concurrentEtag = FeatureVersionToken.Compute(concurrentFeature.Value);

        var body = method == "PUT"
            ? """{"type":"Feature","geometry":null,"properties":{"name":"ClientUpdate"}}"""
            : """{"properties":{"name":"ClientUpdate"}}""";
        var mediaType = method == "PUT" ? MediaTypes.GeoJson : "application/merge-patch+json";
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/ogc/features/collections/{TestLayerId}/items/{existingId}")
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        };
        request.Headers.TryAddWithoutValidation("If-None-Match", concurrentEtag);

        using var response = await fixture.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ReplaceFeature_OmittingRequiredAttribute_ReturnsBadRequestAndPreservesStoredValue()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "KeepRequired");
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false });
        try
        {
            using var content = new StringContent(
                """{"type":"Feature","geometry":null,"properties":{"category":"park"}}""",
                Encoding.UTF8,
                MediaTypes.GeoJson);
            using var response = await _fixture.Client.PutAsync(
                $"/ogc/features/collections/{TestLayerId}/items/{existingId}",
                content);

            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("name");
        }
        finally
        {
            _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true });
        }

        using var persisted = await _fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        (await persisted.Content.ReadAsStringAsync()).Should().Contain("KeepRequired");
    }

    private sealed class ThrowingFeatureChangeEventPublisher : IFeatureChangeEventPublisher
    {
        public Task PublishAsync(FeatureChangeEventRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("publish failed");

        public Task PublishStrictAsync(FeatureChangeEventRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("publish failed");
    }

}

public sealed class OgcFeaturesTransactionTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Community);

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}
