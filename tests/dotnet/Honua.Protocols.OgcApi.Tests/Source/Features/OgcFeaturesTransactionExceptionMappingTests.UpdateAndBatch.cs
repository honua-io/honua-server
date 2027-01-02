// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Npgsql;
using NSubstitute;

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

    [IntegrationTheory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task UpdateFeature_WhenTheServiceIsUnavailable_Returns503(string method)
    {
        await using var fixture = CreateFixtureWithUpdateException(() => new ServiceUnavailableException("The store is unavailable."));
        await fixture.InitializeAsync();

        using var response = method == "PUT" ? await SendReplaceAsync(fixture) : await SendPatchAsync(fixture);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await response.Content.ReadAsStringAsync());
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
