// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Server.Features.Studio.Models;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Studio;

public sealed partial class StudioPackageEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/drafts/{draftId}/revisions")]
    [Endpoint("GET /api/v1/studio/drafts/{draftId}/revisions/{generation}")]
    [Endpoint("POST /api/v1/studio/drafts/{draftId}/revisions/{generation}/restore")]
    public async Task StudioDraftRevisionsEndpoints_ListGetRestoreWithIdempotencyAndRejectStaleOrMissing()
    {
        var originalEnvelope = BuildEnvelope("roads = 1") with
        {
            Bindings = [new StudioPackageBinding { Key = "roads", Kind = "layer", Ref = "services/city/layers/roads" }],
            Dependencies = [new StudioPackageDependency { Kind = "style", Ref = "styles/roads-styled" }],
        };
        var created = await CreateAndAdvanceDraftToGenerationThreeAsync(originalEnvelope);

        await AssertRevisionHistoryAndValidationErrorsAsync(created.DraftId);
        await AssertIdempotentRestoreAndReloadAsync(created, originalEnvelope);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/drafts/{draftId}/revisions")]
    [Endpoint("GET /api/v1/studio/drafts/{draftId}/revisions/{generation}")]
    [Endpoint("POST /api/v1/studio/drafts/{draftId}/revisions/{generation}/restore")]
    public async Task StudioDraftRevisionsEndpoints_RefuseCrossOwnerReadsAndRestoreWithoutWrites()
    {
        await using var endUserFixture = await CreateEndUserFixtureAsync();
        var apiKeyStore = endUserFixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var aliceKey = await apiKeyStore.CreateAsync("alice-rev", ["studio:enduser"], null, null, CancellationToken.None);
        var bobKey = await apiKeyStore.CreateAsync("bob-rev", ["studio:enduser"], null, null, CancellationToken.None);

        using var aliceClient = endUserFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", aliceKey.Key));
        using var bobClient = endUserFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", bobKey.Key));

        var created = await CreateAndUpdateEndUserDraftAsync(aliceClient);
        await AssertAllRevisionRoutesForbiddenAsync(bobClient, created.DraftId, expectedGeneration: 2);
        await AssertAllRevisionRoutesForbiddenAsync(bobClient, Guid.NewGuid(), expectedGeneration: 1);

        var aliceCheck = await aliceClient.GetAsync($"/api/v1/studio/package-drafts/{created.DraftId:D}");
        aliceCheck.StatusCode.Should().Be(HttpStatusCode.OK);
        var current = await ReadAsync<StudioPackageDraft>(aliceCheck, StudioApiJsonContext.Default.ApiResponseStudioPackageDraft);
        current.Generation.Should().Be(2);
    }

    private async Task<StudioPackageDraft> CreateAndAdvanceDraftToGenerationThreeAsync(StudioPackageEnvelope originalEnvelope)
    {
        var createResponse = await PostAsync(
            "/api/v1/studio/package-drafts",
            new CreateStudioPackageDraftRequest
            {
                PackageKey = $"revision-restore-{Guid.NewGuid():N}",
                WorkspaceId = "ws-build",
                Envelope = originalEnvelope,
            },
            StudioApiJsonContext.Default.CreateStudioPackageDraftRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await ReadAsync<StudioPackageDraft>(createResponse, StudioApiJsonContext.Default.ApiResponseStudioPackageDraft);

        var gen2 = await PutDraftEnvelopeAsync(created, "1=0");
        var gen3 = await PutDraftEnvelopeAsync(gen2, "2=0");
        gen3.Generation.Should().Be(3);
        return created;
    }

    private async Task<StudioPackageDraft> PutDraftEnvelopeAsync(StudioPackageDraft draft, string whereClause)
    {
        var response = await PutAsync(
            $"/api/v1/studio/package-drafts/{draft.DraftId:D}",
            new UpdateStudioPackageDraftRequest
            {
                PackageKey = draft.PackageKey,
                WorkspaceId = draft.WorkspaceId,
                Envelope = BuildEnvelope(whereClause) with { Bindings = [], Dependencies = [] },
                Generation = draft.Generation,
            },
            StudioApiJsonContext.Default.UpdateStudioPackageDraftRequest);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadAsync<StudioPackageDraft>(response, StudioApiJsonContext.Default.ApiResponseStudioPackageDraft);
    }

    private async Task AssertRevisionHistoryAndValidationErrorsAsync(Guid draftId)
    {
        var page1 = await ReadAsync<StudioDraftRevisionListResponse>(
            await _client.GetAsync($"/api/v1/studio/drafts/{draftId:D}/revisions?limit=1"),
            StudioApiJsonContext.Default.ApiResponseStudioDraftRevisionListResponse);
        page1.CurrentGeneration.Should().Be(3);
        page1.Items.Should().ContainSingle().Which.Generation.Should().Be(2);

        var page2 = await ReadAsync<StudioDraftRevisionListResponse>(
            await _client.GetAsync($"/api/v1/studio/drafts/{draftId:D}/revisions?beforeGeneration=2&limit=5"),
            StudioApiJsonContext.Default.ApiResponseStudioDraftRevisionListResponse);
        page2.Items.Should().ContainSingle().Which.Generation.Should().Be(1);

        var rev1 = await ReadAsync<StudioDraftRevision>(
            await _client.GetAsync($"/api/v1/studio/drafts/{draftId:D}/revisions/1"),
            StudioApiJsonContext.Default.ApiResponseStudioDraftRevision);
        rev1.Generation.Should().Be(1);
        rev1.Envelope.Body!.Value.GetProperty("where").GetString().Should().Be("roads = 1");

        (await PostAsync($"/api/v1/studio/drafts/{draftId:D}/revisions/1/restore",
            new RestoreStudioDraftRevisionRequest { ExpectedGeneration = 2 },
            StudioApiJsonContext.Default.RestoreStudioDraftRevisionRequest)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PostAsync($"/api/v1/studio/drafts/{draftId:D}/revisions/99/restore",
            new RestoreStudioDraftRevisionRequest { ExpectedGeneration = 3 },
            StudioApiJsonContext.Default.RestoreStudioDraftRevisionRequest)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/api/v1/studio/drafts/{draftId:D}/revisions?beforeGeneration=0"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/v1/studio/drafts/{draftId:D}/revisions/0"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync($"/api/v1/studio/drafts/{draftId:D}/revisions/0/restore",
            new RestoreStudioDraftRevisionRequest { ExpectedGeneration = 3 },
            StudioApiJsonContext.Default.RestoreStudioDraftRevisionRequest)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync($"/api/v1/studio/drafts/{draftId:D}/revisions/1/restore",
            new RestoreStudioDraftRevisionRequest { ExpectedGeneration = 0 },
            StudioApiJsonContext.Default.RestoreStudioDraftRevisionRequest)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task AssertIdempotentRestoreAndReloadAsync(StudioPackageDraft created, StudioPackageEnvelope originalEnvelope)
    {
        var spec = new StudioRestoreRequestSpec(1, 3, $"restore-{Guid.NewGuid():N}");
        using var firstRestore = CreateRestoreRequest(created.DraftId, spec);
        var firstResponse = await _client.SendAsync(firstRestore);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var operationId = firstResponse.Headers.GetValues("X-Honua-Operation-Instance-Id").Single();
        var restored = await ReadAsync<StudioPackageDraft>(
            firstResponse, StudioApiJsonContext.Default.ApiResponseStudioPackageDraft);
        restored.Generation.Should().Be(4);
        restored.ItemId.Should().Be(created.ItemId);
        restored.PackageKey.Should().Be(created.PackageKey);
        restored.WorkspaceId.Should().Be("ws-build");
        restored.Envelope.Body!.Value.GetProperty("where").GetString().Should().Be("roads = 1");
        restored.Envelope.Bindings.Should().ContainSingle(b => b.Key == "roads");
        restored.Envelope.Dependencies.Should().ContainSingle(d => d.Ref == "styles/roads-styled");

        using var replayRestore = CreateRestoreRequest(created.DraftId, spec);
        var replayResponse = await _client.SendAsync(replayRestore);
        replayResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        replayResponse.Headers.GetValues("X-Honua-Operation-Instance-Id").Single().Should().Be(operationId);
        (await ReadAsync<StudioPackageDraft>(replayResponse, StudioApiJsonContext.Default.ApiResponseStudioPackageDraft))
            .Generation.Should().Be(4);

        var reloaded = await ReadAsync<StudioPackageDraft>(
            await _client.GetAsync($"/api/v1/studio/package-drafts/{created.DraftId:D}"),
            StudioApiJsonContext.Default.ApiResponseStudioPackageDraft);
        reloaded.Generation.Should().Be(4);
        JsonElement.DeepEquals(reloaded.Envelope.Body!.Value, originalEnvelope.Body!.Value).Should().BeTrue();
    }

    private static async Task<StudioPackageDraft> CreateAndUpdateEndUserDraftAsync(HttpClient client)
    {
        using var createContent = JsonContent(
            new CreateStudioPackageDraftRequest
            {
                PackageKey = $"alice-rev-{Guid.NewGuid():N}",
                WorkspaceId = "studio",
                Envelope = BuildEnvelope("1=1"),
            },
            StudioApiJsonContext.Default.CreateStudioPackageDraftRequest);
        var createResponse = await client.PostAsync("/api/v1/studio/package-drafts", createContent);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await ReadAsync<StudioPackageDraft>(createResponse, StudioApiJsonContext.Default.ApiResponseStudioPackageDraft);

        using var updateContent = JsonContent(
            new UpdateStudioPackageDraftRequest
            {
                PackageKey = created.PackageKey,
                WorkspaceId = created.WorkspaceId,
                Envelope = BuildEnvelope("2=2"),
                Generation = created.Generation,
            },
            StudioApiJsonContext.Default.UpdateStudioPackageDraftRequest);
        (await client.PutAsync($"/api/v1/studio/package-drafts/{created.DraftId:D}", updateContent))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return created;
    }

    private static async Task AssertAllRevisionRoutesForbiddenAsync(
        HttpClient client,
        Guid draftId,
        long expectedGeneration)
    {
        (await client.GetAsync($"/api/v1/studio/drafts/{draftId:D}/revisions"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/v1/studio/drafts/{draftId:D}/revisions/1"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var restoreContent = JsonContent(
            new RestoreStudioDraftRevisionRequest { ExpectedGeneration = expectedGeneration },
            StudioApiJsonContext.Default.RestoreStudioDraftRevisionRequest);
        (await client.PostAsync($"/api/v1/studio/drafts/{draftId:D}/revisions/1/restore", restoreContent))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static HttpRequestMessage CreateRestoreRequest(Guid draftId, StudioRestoreRequestSpec spec)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/studio/drafts/{draftId:D}/revisions/{spec.TargetGeneration}/restore")
        {
            Content = JsonContent(
                new RestoreStudioDraftRevisionRequest { ExpectedGeneration = spec.ExpectedGeneration },
                StudioApiJsonContext.Default.RestoreStudioDraftRevisionRequest),
        };
        request.Headers.Add("Idempotency-Key", spec.IdempotencyKey);
        return request;
    }

    private readonly record struct StudioRestoreRequestSpec(
        long TargetGeneration,
        long ExpectedGeneration,
        string IdempotencyKey);
}
