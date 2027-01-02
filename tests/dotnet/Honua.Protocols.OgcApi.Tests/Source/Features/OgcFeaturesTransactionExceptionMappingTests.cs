// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed partial class OgcFeaturesTransactionExceptionMappingTests
{
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ReplaceFeature_WhenWriterThrowsUnexpectedInvalidOperation_ReturnsInternalServerError()
    {
        var fixture = CreateFixtureWithUpdateException(() => new InvalidOperationException("unexpected writer failure"));
        await fixture.InitializeAsync();

        try
        {
            var existingId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Replace Target");
            var payload = CreateGeoJsonFeaturePayload(existingId, "Replace Updated");

            using var content = new StringContent(payload, Encoding.UTF8, MediaTypes.GeoJson);
            var response = await fixture.Client.PutAsync(
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/{existingId}",
                content);

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("unexpected writer failure");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ReplaceFeature_WhenWriterThrowsResourceNotFound_ReturnsNotFound()
    {
        var fixture = CreateFixtureWithUpdateException(() => new ResourceNotFoundException("feature missing"));
        await fixture.InitializeAsync();

        try
        {
            var existingId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Replace Target");
            var payload = CreateGeoJsonFeaturePayload(existingId, "Replace Updated");

            using var content = new StringContent(payload, Encoding.UTF8, MediaTypes.GeoJson);
            var response = await fixture.Client.PutAsync(
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/{existingId}",
                content);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData("PUT", MediaTypes.GeoJson)]
    [InlineData("PATCH", "application/merge-patch+json")]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WhenTheEditIsInvalid_ReturnsBadRequest(string method, string mediaType)
    {
        await using var fixture = CreateFixtureWithUpdateException(() => new ValidationException("The edit is invalid."));
        await fixture.InitializeAsync();
        var existingId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Update Target");
        using var request = new HttpRequestMessage(
            new HttpMethod(method),
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/{existingId}")
        {
            Content = new StringContent(CreateGeoJsonFeaturePayload(existingId, "Updated"), Encoding.UTF8, mediaType)
        };

        using var response = await fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_WhenWriterThrowsUnexpectedInvalidOperation_ReturnsInternalServerError()
    {
        var fixture = CreateFixtureWithUpdateException(() => new InvalidOperationException("unexpected writer failure"));
        await fixture.InitializeAsync();

        try
        {
            var existingId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Patch Target");

            using var patchRequest = new HttpRequestMessage(
                HttpMethod.Patch,
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/{existingId}")
            {
                Content = new StringContent(
                    """{"properties":{"name":"Patch Updated"}}""",
                    Encoding.UTF8,
                    "application/merge-patch+json")
            };

            var response = await fixture.Client.SendAsync(patchRequest);

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("unexpected writer failure");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchFeature_WhenWriterThrowsResourceNotFound_ReturnsNotFound()
    {
        var fixture = CreateFixtureWithUpdateException(() => new ResourceNotFoundException("feature missing"));
        await fixture.InitializeAsync();

        try
        {
            var existingId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Patch Target");

            using var patchRequest = new HttpRequestMessage(
                HttpMethod.Patch,
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/{existingId}")
            {
                Content = new StringContent(
                    """{"properties":{"name":"Patch Updated"}}""",
                    Encoding.UTF8,
                    "application/merge-patch+json")
            };

            var response = await fixture.Client.SendAsync(patchRequest);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WhenWriterThrowsTransientDatabaseException_Returns503WithRetryAfter()
    {
        var fixture = CreateFixtureWithUpdateException(() =>
            new PostgresException("connection failure", "FATAL", "FATAL", "08006"));
        await fixture.InitializeAsync();

        try
        {
            var payload = CreateGeoJsonFeaturePayload(0, "Transient Create");
            using var content = new StringContent(payload, Encoding.UTF8, MediaTypes.GeoJson);
            var response = await fixture.Client.PostAsync(
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items",
                content);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter.Should().NotBeNull();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task DeleteFeature_WhenWriterThrowsTransientDatabaseException_Returns503WithRetryAfter()
    {
        var fixture = CreateFixtureWithUpdateException(() =>
            new PostgresException("connection failure", "FATAL", "FATAL", "08006"));
        await fixture.InitializeAsync();

        try
        {
            var existingId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Transient Delete");
            var response = await fixture.Client.DeleteAsync(
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/{existingId}");

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter.Should().NotBeNull();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WhenCommitOutcomeIsUnknown_ReturnsUnknownDetailAndInvalidatesCache()
    {
        var fixture = CreateFixtureWithEditResult(FeatureEditResult.FailureWithUnknownCommitOutcome(
            createResults: [EditOperationResult.FailureWithUnknownCommitOutcome("commit ack lost")]));
        await fixture.InitializeAsync();

        try
        {
            _ = new SchemaContext { CurrentSchema = fixture.CurrentSchema };
            var (cache, cacheKey) = await SeedLayerCacheAsync(fixture);
            var payload = CreateGeoJsonFeaturePayload(0, "Unknown Create");
            using var content = new StringContent(payload, Encoding.UTF8, MediaTypes.GeoJson);
            var response = await fixture.Client.PostAsync(
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items",
                content);

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain("commit outcome is unknown");
            (await cache.GetAsync<string>(cacheKey)).Should().BeNull();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task DeleteFeature_WhenCommitOutcomeIsUnknown_ReturnsUnknownDetailAndInvalidatesCache()
    {
        var fixture = CreateFixtureWithEditResult(FeatureEditResult.FailureWithUnknownCommitOutcome(
            deleteResults: [EditOperationResult.FailureWithUnknownCommitOutcome("commit ack lost")]));
        await fixture.InitializeAsync();

        try
        {
            _ = new SchemaContext { CurrentSchema = fixture.CurrentSchema };
            var existingId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Unknown Delete");
            var (cache, cacheKey) = await SeedLayerCacheAsync(fixture);
            var response = await fixture.Client.DeleteAsync(
                $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/{existingId}");

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain("commit outcome is unknown");
            (await cache.GetAsync<string>(cacheKey)).Should().BeNull();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateFixtureWithEditResult(FeatureEditResult result)
    {
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(_ => Task.FromResult(result));

        return new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Cache:Enabled", "true");
                builder.UseSetting("Cache:ResponseCachingEnabled", "true");
            })
            .ReplaceService<IFeatureWriter>(writer);
    }

    private static async Task<(CacheServiceResponseCache Cache, string CacheKey)> SeedLayerCacheAsync(WebAppFixture fixture)
    {
        const string cacheKey = "query:featureserver:service:test:layer:0:ogc-unknown-commit";
        var cache = new CacheServiceResponseCache(fixture.Services.GetRequiredService<ICacheService>());
        await cache.SetAsync(cacheKey, "before-edit", TimeSpan.FromMinutes(5));
        (await cache.GetAsync<string>(cacheKey)).Should().Be("before-edit");
        return (cache, cacheKey);
    }

    private static WebAppFixture CreateFixtureWithUpdateException(Func<Exception> exceptionFactory)
    {
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(_ => Task.FromException<FeatureEditResult>(exceptionFactory()));

        return new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFeatureWriter>(writer);
    }

    private static string CreateGeoJsonFeaturePayload(long id, string name)
    {
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = id,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.4194, 37.7749]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = name
            }
        };

        return JsonSerializer.Serialize(feature, OgcJsonContext.Default.GeoJsonFeature);
    }
}
