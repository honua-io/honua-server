// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Infrastructure.StagedUploads;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Scene;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

// Queued jobs: they read their upload when they run, and hold it until they end.
public sealed partial class SceneStagedSourceEndpointTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    [Endpoint("GET /api/v1/admin/scenes/jobs/{jobId}")]
    public async Task IngestPointCloud_QueuedJob_KeepsTheExpiredUploadUntilItHasRun()
    {
        var cloud = PointCloudSceneFixtures.ColoredGridGeographic();
        var reference = await StageAsync(cloud, "cloud.las");
        var release = await OccupyTheOnlySlotAsync();
        using var accepted = await IngestAsync("pointcloud", reference, ("async", "true"));
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());
        var jobId = (await accepted.Content.ReadFromJsonAsync<SceneJobAcceptedResponse>())!.JobId;

        await ExpireUploadsAsync();
        await _fixture.GetService<StagedUploadMaintenance>().RunOnceAsync();

        (await LeaseHoldersAsync()).Should().Equal($"scene-job:{jobId}");
        var queued = await GetJobAsync(jobId);
        (queued.Status, queued.SourceReference).Should().Be(("queued", reference));
        (await StoredJobAsync()).Should().Be((reference, (long)cloud.Length), "a waiting job holds capacity for its whole file");
        release.SetResult();
        (await WaitForJobAsync(jobId)).Status.Should().Be("succeeded");
        await WaitUntilAsync(async () => (await LeaseHoldersAsync()).Count == 0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/archive")]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    [Endpoint("POST /api/v1/admin/scenes/ingest/citygml")]
    [Endpoint("GET /api/v1/admin/scenes/jobs/{jobId}")]
    public async Task Ingest_QueuedJobWithAStagedUpload_ReadsItAndPublishes()
    {
        await ShouldPublishFromTheQueueAsync("archive", await StageAsync(SceneWorkflowEndpointsTests.BuildValidTilesetZip(), "tileset.zip"));
        await ShouldPublishFromTheQueueAsync("model", await StageAsync(_model, "tower.obj"));
        await ShouldPublishFromTheQueueAsync("citygml", await StageAsync(CityGmlSceneFixtures.SingleBuildingGeographic(), "building.gml"));
        await WaitUntilAsync(async () => (await LeaseHoldersAsync()).Count == 0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/archive")]
    [Endpoint("GET /api/v1/admin/scenes/jobs/{jobId}")]
    public async Task IngestArchive_QueuedJobFails_ReleasesTheUpload()
    {
        var reference = await StageAsync("not an archive"u8.ToArray(), "tileset.3tz");
        using var accepted = await IngestAsync("archive", reference, ("async", "true"));
        var jobId = (await accepted.Content.ReadFromJsonAsync<SceneJobAcceptedResponse>())!.JobId;

        (await WaitForJobAsync(jobId)).Status.Should().Be("failed");

        await WaitUntilAsync(async () => (await LeaseHoldersAsync()).Count == 0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    [Endpoint("GET /api/v1/admin/scenes/jobs/{jobId}")]
    public async Task IngestPointCloud_QueuedProjectedUpload_IsConvertedWhenItsJobRuns()
    {
        _converter.Converted = PointCloudSceneFixtures.ColoredGridGeographic();
        var reference = await StageAsync("projected"u8.ToArray(), "cloud.las");
        var release = await OccupyTheOnlySlotAsync();
        var jobId = await SubmitProjectedAsync(reference);
        _converter.Received.Should().BeNull("a queued job has not read its upload");

        release.SetResult();

        (await WaitForJobAsync(jobId)).Status.Should().Be("succeeded");
        _converter.Received.Should().Equal("projected"u8.ToArray());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    [Endpoint("GET /api/v1/admin/scenes/jobs/{jobId}")]
    public async Task IngestPointCloud_QueuedUploadThatCannotBeConverted_FailsWithTheReasonAndReleasesTheUpload()
    {
        var reference = await StageAsync("projected"u8.ToArray(), "cloud.las");
        var jobId = await SubmitProjectedAsync(reference);

        var job = await WaitForJobAsync(jobId);

        (job.Status, job.ErrorCode).Should().Be(("failed", "PCLOUD_DECOMPRESS"));
        await WaitUntilAsync(async () => (await LeaseHoldersAsync()).Count == 0);
    }

    private async Task ShouldPublishFromTheQueueAsync(string kind, string reference)
    {
        using var accepted = await IngestAsync(kind, reference, [("async", "true"), .. kind == "model" ? _placement : []]);
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());
        var jobId = (await accepted.Content.ReadFromJsonAsync<SceneJobAcceptedResponse>())!.JobId;

        var job = await WaitForJobAsync(jobId);

        job.Status.Should().Be("succeeded", $"{kind} failed with {job.ErrorCode} {job.ErrorMessage}");
    }

    private async Task<string> SubmitProjectedAsync(string reference)
    {
        using var accepted = await IngestAsync("pointcloud", reference, ("async", "true"), ("sourceEpsg", "EPSG:32610"));
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());
        return (await accepted.Content.ReadFromJsonAsync<SceneJobAcceptedResponse>())!.JobId;
    }

    private async Task<TaskCompletionSource> OccupyTheOnlySlotAsync()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = await _fixture.GetService<SceneJobAdmissionControl>().AdmitAsync(
            new SceneJobSource(SceneSourceKind.Archive, Bytes: 0), CancellationToken.None);
        var submission = new SceneJobSubmission { SourceKind = SceneSourceKind.Archive, RequestedSceneId = null, DisplayName = null, BaseUrl = "https://example.test" };
        var coordinator = _fixture.GetService<SceneJobCoordinator>();
        coordinator.Submit(lease, submission, async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return new SceneJobExecutionResult("occupied", null, null, null, []);
        });
        await WaitUntilAsync(() => Task.FromResult(coordinator.ListJobs(status: "running").Count == 1));
        return release;
    }

    private async Task<SceneJobStatusResponse> GetJobAsync(string jobId)
        => (await _client.GetFromJsonAsync<SceneJobStatusResponse>($"/api/v1/admin/scenes/jobs/{jobId}"))!;

    private async Task<SceneJobStatusResponse> WaitForJobAsync(string jobId)
    {
        await WaitUntilAsync(async () => (await GetJobAsync(jobId)).CompletedAt is not null);
        return await GetJobAsync(jobId);
    }
}
