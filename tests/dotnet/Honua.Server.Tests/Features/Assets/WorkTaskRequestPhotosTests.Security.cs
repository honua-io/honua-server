// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Forms;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Assets;

public sealed partial class WorkTaskRequestPhotosTests
{
    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("POST /api/v1/tasks")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}/content")]
    [SecurityTest]
    public async Task RequestPhotos_WrongPrincipalTaskOrAssetScope_AreDenied()
    {
        using var anonymous = _fixture.CreateClient();
        using var crewA = CrewClient("crew-a");
        using var crewB = CrewClient("crew-b");
        var asset0 = _assets[0].AssetId;
        var asset1 = _assets[1].AssetId;
        var taskId = Guid.NewGuid();
        var photoId = Guid.NewGuid();

        (await StagePhotoAsync(anonymous, (taskId, photoId), (asset0, "a.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await StagePhotoAsync(crewA, (taskId, photoId), (asset0, "a.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        await AssertCrossPrincipalDeniedAsync(crewB, anonymous, (taskId, photoId, asset0));
        (await StagePhotoAsync(crewA, (taskId, Guid.NewGuid()), (asset1, "other-asset.jpg", "image/jpeg", SampleJpegB)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PostCreateAsync(crewA, AssetRequest(Guid.NewGuid(), asset0, [photoId]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostCreateAsync(crewA, AssetRequest(taskId, asset1, [photoId]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AssetTestData.CountAsync(_fixture, "work_tasks")).Should().Be(0);
        (await AssetTestData.ScalarAsync(_fixture,
            $"SELECT status FROM honua.work_task_request_photos WHERE photo_id = '{photoId}'")).Should().Be("ready");
    }

    private async Task AssertCrossPrincipalDeniedAsync(HttpClient otherCrew, HttpClient anonymous, (Guid TaskId, Guid PhotoId, string AssetId) target)
    {
        (await StagePhotoAsync(otherCrew, (target.TaskId, target.PhotoId), (target.AssetId, "a.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StagePhotoAsync(otherCrew, (target.TaskId, Guid.NewGuid()), (target.AssetId, "b.jpg", "image/jpeg", SampleJpegB)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await otherCrew.GetAsync($"{TasksPath}/{target.TaskId}/request-photos/{target.PhotoId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await otherCrew.GetAsync($"{TasksPath}/{target.TaskId}/request-photos/{target.PhotoId}/content")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.GetAsync($"{TasksPath}/{target.TaskId}/request-photos/{target.PhotoId}/content")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await PostCreateAsync(otherCrew, AssetRequest(target.TaskId, target.AssetId, [target.PhotoId]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("POST /api/v1/tasks")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}/content")]
    [SecurityTest]
    public async Task PermissionRevoked_AfterStagingAndAfterCreate_BlocksCreateReplayAndEvidenceReads()
    {
        var assetId = _assets[0].AssetId;
        var taskId = Guid.NewGuid();
        var photoId = Guid.NewGuid();

        using var authorizedCrew = CrewClient("crew-revoked");
        using var revokedCrew = _fixture.CreateClient();
        SetPrincipal(revokedCrew, "crew-revoked", "reader");

        (await StagePhotoAsync(authorizedCrew, (taskId, photoId), (assetId, "sign.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        // Revoked after staging: create is blocked, staged evidence stays unclaimed and unreadable by revoked caller.
        var createRequest = AssetRequest(taskId, assetId, [photoId]);
        var blockedCreate = await PostCreateAsync(revokedCrew, createRequest);
        blockedCreate.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await revokedCrew.GetAsync($"{TasksPath}/{taskId}/request-photos/{photoId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await revokedCrew.GetAsync($"{TasksPath}/{taskId}/request-photos/{photoId}/content"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AssetTestData.CountAsync(_fixture, "work_tasks")).Should().Be(0);
        (await AssetTestData.ScalarAsync(_fixture,
            $"SELECT status FROM honua.work_task_request_photos WHERE photo_id = '{photoId}'")).Should().Be("ready");

        // Restoring permission lets the crew recover and create the task cleanly.
        var recoveredCreate = await PostCreateAsync(authorizedCrew, createRequest);
        recoveredCreate.StatusCode.Should().Be(HttpStatusCode.Created, await recoveredCreate.Content.ReadAsStringAsync());

        // Revoked after create: receipt replay and all evidence reads are blocked.
        (await PostCreateAsync(revokedCrew, createRequest)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await revokedCrew.GetAsync($"{TasksPath}/{taskId}/request-photos")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await revokedCrew.GetAsync($"{TasksPath}/{taskId}/request-photos/{photoId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await revokedCrew.GetAsync($"{TasksPath}/{taskId}/request-photos/{photoId}/content")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("POST /api/v1/tasks")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}/content")]
    [SecurityTest]
    public async Task LayerScopedApiKey_RevokedAfterStaging_BlocksCreateAndReplay()
    {
        var snapshot = await _fixture.Services.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync();
        var target = FormTargetMetadataResolver.Resolve(snapshot,
            new FormTargetDefinition { ServiceId = WebAppFixture.TestServiceId, LayerId = WebAppFixture.TestLayerId });
        var keyStore = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var key = await keyStore.CreateAsync("field-photo-key",
            [
                $"read:{target.Service!.Metadata.Name}/{target.Resource!.Metadata.Name}",
                $"write:{target.Service!.Metadata.Name}/{target.Resource!.Metadata.Name}",
            ],
            DateTimeOffset.UtcNow.AddMinutes(5), "test", CancellationToken.None);
        try
        {
            using var client = _fixture.CreateClient();
            client.DefaultRequestHeaders.Add("X-API-Key", key.Key);
            var taskId = Guid.NewGuid();
            var photoId = Guid.NewGuid();
            var assetId = _assets[0].AssetId;

            (await StagePhotoAsync(client, (taskId, photoId), (assetId, "scoped.jpg", "image/jpeg", SampleJpegA)))
                .StatusCode.Should().Be(HttpStatusCode.Created);

            await keyStore.RevokeAsync(key.Record.Id, CancellationToken.None);

            (await PostCreateAsync(client, AssetRequest(taskId, assetId, [photoId])))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await client.GetAsync($"{TasksPath}/{taskId}/request-photos/{photoId}/content"))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await AssetTestData.CountAsync(_fixture, "work_tasks")).Should().Be(0);
        }
        finally
        {
            await keyStore.RevokeAsync(key.Record.Id, CancellationToken.None);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}/content")]
    public void OpenApi_PublishesRequestPhotoRoutesAndTaskPhotoContracts()
    {
        var descriptions = _fixture.Services
            .GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items
            .SelectMany(static group => group.Items)
            .ToArray();

        var stage = FindOperation(descriptions, "PUT", "StageWorkTaskRequestPhoto");
        stage.SupportedResponseTypes.Select(static response => response.StatusCode)
            .Should().Contain([201, 200, 400, 401, 403, 404, 409, 429]);

        var list = FindOperation(descriptions, "GET", "ListWorkTaskRequestPhotos");
        list.SupportedResponseTypes.Select(static response => response.StatusCode)
            .Should().Contain([200, 401, 404]);

        var metadata = FindOperation(descriptions, "GET", "GetWorkTaskRequestPhoto");
        metadata.SupportedResponseTypes.Select(static response => response.StatusCode)
            .Should().Contain([200, 401, 404]);

        var download = FindOperation(descriptions, "GET", "DownloadWorkTaskRequestPhoto");
        download.SupportedResponseTypes.Select(static response => response.StatusCode)
            .Should().Contain([200, 401, 404]);

        var create = FindOperation(descriptions, "POST", "CreateWorkTask");
        create.ParameterDescriptions.Should().Contain(parameter => parameter.Type == typeof(WorkTaskCreateRequest));
        typeof(WorkTaskCreateRequest).GetProperty(nameof(WorkTaskCreateRequest.RequestPhotoIds)).Should().NotBeNull();
        typeof(WorkTask).GetProperty(nameof(WorkTask.RequestPhotos)).Should().NotBeNull();
    }

    private static ApiDescription FindOperation(ApiDescription[] descriptions, string method, string endpointName)
    {
        var matches = descriptions.Where(description =>
            string.Equals(description.HttpMethod, method, StringComparison.Ordinal)
            && description.ActionDescriptor.EndpointMetadata
                .OfType<IEndpointNameMetadata>()
                .Any(meta => string.Equals(meta.EndpointName, endpointName, StringComparison.Ordinal)))
            .ToArray();
        matches.Should().ContainSingle($"OpenAPI should publish {method} {endpointName}");
        return matches[0];
    }
}
