// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcFeaturesTransactionExceptionMappingTests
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

    [IntegrationTheory]
    [InlineData("UPDATE", 412)]
    [InlineData("UPDATE", 409)]
    [InlineData("DELETE", 412)]
    [InlineData("DELETE", 409)]
    [Operation(Operations.BulkUpdate)]
    [Operation(Operations.BulkDelete)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WhenWriterReturnsConflictOrPreconditionFailure_PreservesStatusCode(string operationType, int expectedItemStatus)
    {
        var writer = Substitute.For<IFeatureWriter>();
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ReplaceService<IFeatureWriter>(writer);
        await fixture.InitializeAsync();

        var existingId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Batch Conflict Target");
        var failure = expectedItemStatus == 412
            ? EditOperationResult.PreconditionFailed(existingId)
            : EditOperationResult.Failure(EditOperationResult.ConcurrentChangeMessage, EditOperationResult.ConcurrentChangeErrorCode, existingId);
        writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(
            Task.FromResult(CreateRolledBackResult(operationType, failure)));

        var batchRequest = new BatchRequest
        {
            Operations =
            [
                new BatchOperation
                {
                    Id = "op-conflict",
                    Type = operationType,
                    FeatureId = existingId.ToString(CultureInfo.InvariantCulture),
                    Feature = operationType == "UPDATE"
                        ? new GeoJsonFeature { Type = "Feature", Properties = new Dictionary<string, object?> { ["name"] = "Updated" } }
                        : null
                }
            ]
        };
        using var content = new StringContent(JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest), Encoding.UTF8, MediaTypes.Json);
        using var response = await fixture.Client.PostAsync($"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/batch", content);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        JsonSerializer.Deserialize(body, OgcJsonContext.Default.BatchOperationResponse)!.Results.Should().ContainSingle()
            .Which.StatusCode.Should().Be(expectedItemStatus);
    }

    private static FeatureEditResult CreateRolledBackResult(string operationType, EditOperationResult failure)
        => new()
        {
            CreatedCount = 0,
            UpdatedCount = 0,
            DeletedCount = 0,
            UpdateResults = operationType == "UPDATE" ? [failure] : [],
            DeleteResults = operationType == "DELETE" ? [failure] : [],
            WasRolledBack = true
        };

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
