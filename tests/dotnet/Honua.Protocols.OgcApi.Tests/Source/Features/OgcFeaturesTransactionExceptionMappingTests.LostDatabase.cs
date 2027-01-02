// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed partial class OgcFeaturesTransactionExceptionMappingTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public Task CreateFeature_WhenTheDatabaseIsLost_SaysTheWriteMayBeStored()
        => AssertLostDatabaseIsReportedAsync(SendCreateAsync);

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public Task ReplaceFeature_WhenTheDatabaseIsLost_SaysTheWriteMayBeStored()
        => AssertLostDatabaseIsReportedAsync(SendReplaceAsync);

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public Task PatchFeature_WhenTheDatabaseIsLost_SaysTheWriteMayBeStored()
        => AssertLostDatabaseIsReportedAsync(SendPatchAsync);

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public Task DeleteFeature_WhenTheDatabaseIsLost_SaysTheWriteMayBeStored()
        => AssertLostDatabaseIsReportedAsync(SendDeleteAsync);

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public Task Batch_WhenTheDatabaseIsLost_SaysTheWriteMayBeStored()
        => AssertLostDatabaseIsReportedAsync(SendBatchAsync);

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_RepeatedAfterAnUnknownCommit_IsNotStoredTwice()
    {
        var unknown = EditOperationResult.FailureWithUnknownCommitOutcome("commit ack lost");
        await using var fixture = CreateFixtureWithEditResult(
            FeatureEditResult.FailureWithUnknownCommitOutcome(createResults: [unknown], updateResults: [], deleteResults: []));
        await fixture.InitializeAsync();
        fixture.Client.DefaultRequestHeaders.Add("Idempotency-Key", $"unknown-commit-{Guid.NewGuid():N}");

        using var first = await SendCreateAsync(fixture);
        using var repeated = await SendCreateAsync(fixture);

        first.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        repeated.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    private static async Task AssertLostDatabaseIsReportedAsync(Func<WebAppFixture, Task<HttpResponseMessage>> sendWriteAsync)
    {
        await using var lostBeforeTheAnswer = CreateFixtureWithUpdateException(() =>
            new PostgresException("connection failure", "FATAL", "FATAL", "08006"));
        await lostBeforeTheAnswer.InitializeAsync();
        await AssertInterruptedWriteAsync(lostBeforeTheAnswer, sendWriteAsync);

        var unknown = EditOperationResult.FailureWithUnknownCommitOutcome("commit ack lost") with
        {
            ErrorCode = EditOperationResult.DatabaseUnavailableErrorCode
        };
        await using var lostDuringTheCommit = CreateFixtureWithEditResult(FeatureEditResult.FailureWithUnknownCommitOutcome(
            createResults: [unknown],
            updateResults: [unknown],
            deleteResults: [unknown]));
        await lostDuringTheCommit.InitializeAsync();
        _ = new SchemaContext { CurrentSchema = lostDuringTheCommit.CurrentSchema };
        var (cache, cacheKey) = await SeedLayerCacheAsync(lostDuringTheCommit);
        await AssertInterruptedWriteAsync(lostDuringTheCommit, sendWriteAsync);
        (await cache.GetAsync<string>(cacheKey)).Should().BeNull();
    }

    private static async Task AssertInterruptedWriteAsync(
        WebAppFixture fixture, Func<WebAppFixture, Task<HttpResponseMessage>> sendWriteAsync)
    {
        using var response = await sendWriteAsync(fixture);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, body);
        response.Headers.RetryAfter.Should().NotBeNull();
        body.Should().Contain(ExceptionMapper.InterruptedWriteDetail);
    }

    private static async Task<HttpResponseMessage> SendCreateAsync(WebAppFixture fixture)
    {
        using var content = new StringContent(CreateGeoJsonFeaturePayload(0, "Created"), Encoding.UTF8, MediaTypes.GeoJson);
        return await fixture.Client.PostAsync(ItemsPath, content);
    }

    private static async Task<HttpResponseMessage> SendDeleteAsync(WebAppFixture fixture)
    {
        var id = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Delete Target");
        return await fixture.Client.DeleteAsync($"{ItemsPath}/{id}");
    }
}
