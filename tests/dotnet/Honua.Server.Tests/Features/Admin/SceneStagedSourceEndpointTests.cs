// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Db.Postgres.Features.StagedUploads;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Scene;
using Honua.Infrastructure.StagedUploads;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Scene;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.Server.Tests.Features.StagedUploads;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using static Honua.Server.Tests.Features.StagedUploads.UploadSessionClient;

namespace Honua.Server.Tests.Features.Admin;

// Scene ingest from a file that was uploaded in an upload session instead of in the request.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class SceneStagedSourceEndpointTests : IAsyncLifetime
{
    private const string AdminPassword = "scene-staged-source-admin-key";
    private const string IngestPath = "/api/v1/admin/scenes/ingest";
    private const int MaxSourceBytes = 64 * 1024;
    private static readonly byte[] _model = "v -5 0 -5\nv 5 0 -5\nv 5 0 5\nv -5 10 0\nf 1 2 4\nf 2 3 4\nf 3 1 4\n"u8.ToArray();
    private static readonly (string, string)[] _placement = [("longitude", "-157.8581"), ("latitude", "21.3069")];

    private readonly DirectoryInfo _output = Directory.CreateTempSubdirectory("honua-scene-staged-");
    private readonly PointCloudConverter _converter = new();
    private readonly ReadFault _readFault = new();
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;
    private UploadSessionClient _uploads = null!;

    public SceneStagedSourceEndpointTests() => _fixture = new WebAppFixture()
        .UseSeed("tests/seed/server.yaml")
        .UsePrivateDatabase()
        .WithTestLicense(HonuaEdition.Enterprise)
        .ReplaceService<IPointCloudDecompressorFactory>(_converter)
        .DecorateService<IStagedContentStore>(store => new FaultyReads(store, _readFault))
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            builder.UseSetting("SceneGeneration:OutputRoot", _output.FullName);
            builder.UseSetting("SceneGeneration:EnableExperimentalAsyncJobs", "true");
            builder.UseSetting("SceneGeneration:Budgets:MaxAdmittedBytes", MaxSourceBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("SceneGeneration:Budgets:MaxRunningJobs", "1");
        });

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = CreateClient(AdminPassword);
        _uploads = new UploadSessionClient(CreateClient(AdminPassword));
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        _uploads.Dispose();
        await _fixture.DisposeAsync();
        _output.Delete(recursive: true);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_StagedUpload_PublishesAndReleasesTheUpload()
    {
        var reference = await StageAsync(_model, "tower.obj");

        using var response = await IngestAsync("model", reference, _placement);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<SceneModelIngestResponse>())!.SourceFormat.Should().Be("obj", "the uploaded file name decides the format");
        (await LeaseHoldersAsync()).Should().BeEmpty();
        (await StoredJobAsync()).Should().Be((reference, (long)_model.Length));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/citygml")]
    public async Task IngestCityGml_StagedUpload_Publishes()
    {
        var reference = await StageAsync(CityGmlSceneFixtures.SingleBuildingGeographic(), "building.gml");

        using var response = await IngestAsync("citygml", reference);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        (await LeaseHoldersAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/archive")]
    public async Task IngestArchive_StagedUploadThatIsNoArchive_FailsAndReleasesTheUpload()
    {
        var reference = await StageAsync("not an archive"u8.ToArray(), "tileset.3tz");

        using var response = await IngestAsync("archive", reference);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await LeaseHoldersAsync()).Should().BeEmpty();
        (await StoredJobAsync()).Reference.Should().Be(reference);
    }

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

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_ReferenceWithABlankFileInput_Publishes()
    {
        using var form = BuildForm(await StageAsync(_model, "tower.obj"), _placement);
        form.Add(new ByteArrayContent([]), "file", "blank");

        using var response = await IngestAsync(_client, "model", form);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_UploadOfAnotherAdministrator_IsNotFound()
    {
        var reference = await StageAsync(_model, "tower.obj");
        var key = await _fixture.GetService<IAdminApiKeyStore>().CreateAsync("other-admin", ["admin:*"], null, "test", CancellationToken.None);
        using var other = CreateClient(key.Key);

        using var response = await IngestAsync(other, "model", BuildForm(reference, _placement));

        await ShouldFailAsync(response, HttpStatusCode.NotFound, "upload.not_found");
        (await LeaseHoldersAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_UnusableReference_ReturnsTheUploadCode()
    {
        await ShouldFailAsync(await IngestAsync("model", "/data/tower.obj", _placement), HttpStatusCode.BadRequest, "upload.invalid_request");
        await ShouldFailAsync(await IngestAsync("model", $"honua-staged:v1:{Guid.NewGuid():N}", _placement), HttpStatusCode.NotFound, "upload.not_found");
        var expired = await StageAsync(_model, "tower.obj");
        await ExpireUploadsAsync();
        await ShouldFailAsync(await IngestAsync("model", expired, _placement), HttpStatusCode.Gone, "upload.expired");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_FileAndReference_IsRejected()
    {
        using var form = BuildForm(await StageAsync(_model, "tower.obj"), _placement);
        form.Add(new ByteArrayContent(_model), "file", "tower.obj");

        using var response = await IngestAsync(_client, "model", form);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not both");
        (await LeaseHoldersAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_StagedUploadBeyondTheSourceBudget_IsTooLargeAndReleased()
    {
        var padded = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(_model).PadRight(MaxSourceBytes + 1, '\n'));
        var reference = await StageAsync(padded, "tower.obj");

        using var response = await IngestAsync("model", reference, _placement);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await LeaseHoldersAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_UploadThatCannotBeReadToItsEnd_SaysWhetherToRetry()
    {
        var reference = await StageAsync(_model, "tower.obj");
        _readFault.Apply = _ => new MemoryStream(_model[..^1]);
        await ShouldFailAsync(await IngestAsync("model", reference, _placement), HttpStatusCode.Gone, "upload.content_lost");
        _readFault.Apply = _ => new BrokenStream();
        await ShouldFailAsync(await IngestAsync("model", reference, _placement), HttpStatusCode.ServiceUnavailable, "upload.storage_unavailable");
        (await LeaseHoldersAsync()).Should().BeEmpty();
    }

    private HttpClient CreateClient(string apiKey)
        => _fixture.CreateClient(http => http.DefaultRequestHeaders.Add("X-API-Key", apiKey));

    private async Task<string> StageAsync(byte[] content, string fileName)
    {
        using var created = await _uploads.CreateAsync(Describe(content) with { FileName = fileName }, Guid.NewGuid().ToString("N"));
        var id = (await ReadSessionAsync(created)).SessionId;
        await ShouldSucceedAsync(await _uploads.PutPartAsync(id, 1, content));
        return (await _uploads.CompleteSessionAsync(id)).Reference;
    }

    private Task<HttpResponseMessage> IngestAsync(string kind, string reference, params (string Key, string Value)[] fields)
        => IngestAsync(_client, kind, BuildForm(reference, fields));

    private static Task<HttpResponseMessage> IngestAsync(HttpClient client, string kind, MultipartFormDataContent form)
        => client.PostAsync($"{IngestPath}/{kind}", form);

    private static MultipartFormDataContent BuildForm(string reference, params (string Key, string Value)[] fields)
    {
        var form = new MultipartFormDataContent { { new StringContent(reference), "stagedReference" } };
        foreach (var (key, value) in fields)
        {
            form.Add(new StringContent(value), key);
        }

        return form;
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

    private static async Task WaitUntilAsync(Func<Task<bool>> isMet)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await isMet())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        Assert.Fail("The expected state was not reached.");
    }

    private async Task<IReadOnlyList<string>> LeaseHoldersAsync()
        => await QueryAsync(tables => $"SELECT holder_id FROM {tables.Leases}", reader => reader.GetString(0));

    private async Task<(string Reference, long Bytes)> StoredJobAsync()
        => (await QueryAsync(
            _ => "SELECT source_reference, source_bytes FROM honua.scene_job_ledger WHERE source_reference IS NOT NULL",
            reader => (reader.GetString(0), reader.GetInt64(1)))).Single();

    private async Task ExpireUploadsAsync() => await QueryAsync(
        tables => $"UPDATE {tables.Sessions} SET created_at = now() - interval '2 hours', expires_at = now() - interval '1 hour' RETURNING 1", _ => 0);

    private async Task<IReadOnlyList<T>> QueryAsync<T>(Func<StagedUploadDatabase, string> sql, Func<System.Data.Common.DbDataReader, T> read)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        await using var connection = await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql(scope.ServiceProvider.GetRequiredService<StagedUploadDatabase>());
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync())
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    private sealed class PointCloudConverter : IPointCloudDecompressorFactory, IPointCloudDecompressor
    {
        public byte[]? Converted { get; set; }

        public byte[]? Received { get; private set; }

        public IPointCloudDecompressor Create(ClaimsPrincipal principal) => this;

        public Task<byte[]> DecompressAsync(byte[] source, string? sourceSrs, CancellationToken cancellationToken)
        {
            Received = source;
            return Converted is { } converted
                ? Task.FromResult(converted)
                : Task.FromException<byte[]>(new PointCloudDecompressionException("unreadable"));
        }
    }
}
