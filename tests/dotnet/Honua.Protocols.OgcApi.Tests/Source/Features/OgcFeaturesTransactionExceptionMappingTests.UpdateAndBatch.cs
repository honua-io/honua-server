// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed partial class OgcFeaturesTransactionExceptionMappingTests
{
    private static readonly string ItemsPath = $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items";

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public Task ReplaceFeature_WhenWriterThrowsTransientDatabaseException_Returns503WithRetryAfter()
        => AssertTransientWriteFailureIsRetryableAsync(SendReplaceAsync);

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public Task PatchFeature_WhenWriterThrowsTransientDatabaseException_Returns503WithRetryAfter()
        => AssertTransientWriteFailureIsRetryableAsync(SendPatchAsync);

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public Task Batch_WhenWriterThrowsTransientDatabaseException_Returns503WithRetryAfter()
        => AssertTransientWriteFailureIsRetryableAsync(SendBatchAsync);

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public Task ReplaceFeature_WhenCommitOutcomeIsUnknown_ReturnsUnknownDetailAndInvalidatesCache()
        => AssertUnknownCommitIsReportedAsync(SendReplaceAsync, expectedMessageCount: 1);

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public Task PatchFeature_WhenCommitOutcomeIsUnknown_ReturnsUnknownDetailAndInvalidatesCache()
        => AssertUnknownCommitIsReportedAsync(SendPatchAsync, expectedMessageCount: 1);

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public Task Batch_WhenCommitOutcomeIsUnknown_ReportsEveryRowAsUnknownAndInvalidatesCache()
        => AssertUnknownCommitIsReportedAsync(SendBatchAsync, expectedMessageCount: 3);

    private static async Task AssertTransientWriteFailureIsRetryableAsync(
        Func<WebAppFixture, Task<HttpResponseMessage>> sendWriteAsync)
    {
        await using var fixture = CreateFixtureWithUpdateException(() =>
            new PostgresException("connection failure", "FATAL", "FATAL", "08006"));
        await fixture.InitializeAsync();

        using var response = await sendWriteAsync(fixture);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await response.Content.ReadAsStringAsync());
        response.Headers.RetryAfter.Should().NotBeNull();
    }

    private static async Task AssertUnknownCommitIsReportedAsync(
        Func<WebAppFixture, Task<HttpResponseMessage>> sendWriteAsync,
        int expectedMessageCount)
    {
        var unknown = EditOperationResult.FailureWithUnknownCommitOutcome("commit ack lost");
        await using var fixture = CreateFixtureWithEditResult(FeatureEditResult.FailureWithUnknownCommitOutcome(
            createResults: [unknown],
            updateResults: [unknown],
            deleteResults: [unknown]));
        await fixture.InitializeAsync();
        _ = new SchemaContext { CurrentSchema = fixture.CurrentSchema };
        var (cache, cacheKey) = await SeedLayerCacheAsync(fixture);

        using var response = await sendWriteAsync(fixture);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, body);
        body.Split("commit outcome is unknown").Should().HaveCount(expectedMessageCount + 1, body);
        body.Should().NotContain("commit ack lost");
        (await cache.GetAsync<string>(cacheKey)).Should().BeNull();
    }

    private static async Task<HttpResponseMessage> SendReplaceAsync(WebAppFixture fixture)
    {
        var id = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Replace Target");
        using var content = new StringContent(
            CreateGeoJsonFeaturePayload(id, "Replaced"), Encoding.UTF8, MediaTypes.GeoJson);
        return await fixture.Client.PutAsync($"{ItemsPath}/{id}", content);
    }

    private static async Task<HttpResponseMessage> SendPatchAsync(WebAppFixture fixture)
    {
        var id = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Patch Target");
        using var content = new StringContent(
            """{"properties":{"name":"Patched"}}""", Encoding.UTF8, "application/merge-patch+json");
        return await fixture.Client.PatchAsync($"{ItemsPath}/{id}", content);
    }

    private static async Task<HttpResponseMessage> SendBatchAsync(WebAppFixture fixture)
    {
        var updatedId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Batch Update Target");
        var deletedId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Batch Delete Target");
        var batch = new BatchRequest
        {
            Operations =
            [
                new BatchOperation { Id = "create-1", Type = "CREATE", Feature = ParseFeature(0, "Batch Created") },
                new BatchOperation { Id = "update-1", Type = "UPDATE", FeatureId = $"{updatedId}", Feature = ParseFeature(updatedId, "Batch Updated") },
                new BatchOperation { Id = "delete-1", Type = "DELETE", FeatureId = $"{deletedId}" }
            ]
        };
        using var content = new StringContent(
            JsonSerializer.Serialize(batch, OgcJsonContext.Default.BatchRequest), Encoding.UTF8, MediaTypes.Json);
        return await fixture.Client.PostAsync($"{ItemsPath}/batch", content);
    }

    private static GeoJsonFeature ParseFeature(long id, string name)
        => JsonSerializer.Deserialize(CreateGeoJsonFeaturePayload(id, name), OgcJsonContext.Default.GeoJsonFeature)!;
}
