// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.Server.Features.Assets;
using Honua.Server.Tests.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Assets;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed partial class WorkTaskRequestPhotosTests : IAsyncLifetime
{
    private const string TasksPath = "/api/v1/tasks";

    private static readonly byte[] SampleJpegA =
        [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x01, 0x00, 0x48, 0xFF, 0xD9];

    private static readonly byte[] SampleJpegB =
        [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x02, 0x02, 0x00, 0x60, 0xFF, 0xD9];

    private static readonly byte[] SamplePng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
    ];

    private readonly WebAppFixture _fixture = CreateAuthenticatedFixture();
    private Guid _profileId;
    private string _serviceId = null!;
    private IReadOnlyList<(string AssetId, double X)> _assets = [];
    private WorkTaskFormReference _form = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        SetPrincipal(_fixture.Client, "asset-admin", "admin");
        await AssetTestData.ResetAsync(_fixture);
        _form = await AssetTestData.PublishFormAsync(_fixture);
        _assets = await AssetTestData.DiscoverAssetsAsync(_fixture);
        _profileId = await AssetTestData.CreateActiveProfileAsync(_fixture, _form);
        _serviceId = (string)(await AssetTestData.ScalarAsync(_fixture,
            $"SELECT service_id FROM honua.asset_profiles WHERE profile_id = '{_profileId}'"))!;
    }

    public async Task DisposeAsync()
    {
        await AssetTestData.ResetAsync(_fixture);
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("POST /api/v1/tasks")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("GET /api/v1/tasks/{taskId}/request-photos/{photoId}/content")]
    public async Task CreateRequest_TwoRequestsForSameAsset_IsolateTaskEvidenceAndHideFromFeatureAttachments()
    {
        using var crew = CrewClient("crew-a");
        var assetId = _assets[0].AssetId;
        var taskOne = Guid.NewGuid();
        var photoOne = Guid.NewGuid();
        var taskTwo = Guid.NewGuid();
        var photoTwo = Guid.NewGuid();

        var stagedOne = await StagePhotoAsync(crew, (taskOne, photoOne), ("00" + assetId, "sign-1.jpg", "image/jpeg", SampleJpegA));
        var stagedTwo = await StagePhotoAsync(crew, (taskTwo, photoTwo), (assetId, "sign-2.png", "image/png", SamplePng));
        stagedOne.StatusCode.Should().Be(HttpStatusCode.Created, await stagedOne.Content.ReadAsStringAsync());
        stagedTwo.StatusCode.Should().Be(HttpStatusCode.Created, await stagedTwo.Content.ReadAsStringAsync());

        var createdOne = await PostCreateAsync(crew, AssetRequest(taskOne, assetId, [photoOne]));
        var createdTwo = await PostCreateAsync(crew, AssetRequest(taskTwo, assetId, [photoTwo]));
        createdOne.StatusCode.Should().Be(HttpStatusCode.Created, await createdOne.Content.ReadAsStringAsync());
        createdTwo.StatusCode.Should().Be(HttpStatusCode.Created, await createdTwo.Content.ReadAsStringAsync());

        var listOne = await crew.GetFromJsonAsync($"{TasksPath}/{taskOne}/request-photos", AssetsJsonContext.Default.WorkTaskRequestPhotoListResult);
        var listTwo = await crew.GetFromJsonAsync($"{TasksPath}/{taskTwo}/request-photos", AssetsJsonContext.Default.WorkTaskRequestPhotoListResult);
        listOne!.Items.Should().ContainSingle().Which.PhotoId.Should().Be(photoOne);
        listTwo!.Items.Should().ContainSingle().Which.PhotoId.Should().Be(photoTwo);
        await AssertPhotoDownloadAsync(crew, (taskOne, photoOne), (assetId, SampleJpegA));
        await AssertPhotoDownloadAsync(crew, (taskTwo, photoTwo), (assetId, SamplePng));
        (await crew.GetAsync($"{TasksPath}/{taskOne}/request-photos/{photoTwo}/content")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertFeatureAttachmentsEmptyAsync(assetId);
    }

    private async Task AssertPhotoDownloadAsync(HttpClient client, (Guid TaskId, Guid PhotoId) ids, (string AssetId, byte[] Bytes) expected)
    {
        var meta = await client.GetFromJsonAsync($"{TasksPath}/{ids.TaskId}/request-photos/{ids.PhotoId}", AssetsJsonContext.Default.WorkTaskRequestPhoto);
        meta!.Status.Should().Be(WorkTaskRequestPhotoStatus.Claimed);
        meta.AssetId.Should().Be(expected.AssetId);
        meta.Sha256.Should().Be(Sha256(expected.Bytes));

        var bytes = await client.GetAsync($"{TasksPath}/{ids.TaskId}/request-photos/{ids.PhotoId}/content");
        bytes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await bytes.Content.ReadAsByteArrayAsync()).Should().Equal(expected.Bytes);
        bytes.Headers.CacheControl!.NoStore.Should().BeTrue();
        bytes.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
    }

    private async Task AssertFeatureAttachmentsEmptyAsync(string assetId)
    {
        var featureAttachments = await _fixture.Client.GetStringAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/{assetId}/attachments?f=json");
        JsonNode.Parse(featureAttachments)!["attachmentInfos"]!.AsArray()
            .Should().BeEmpty("task-scoped request photos must never appear in feature attachment listings");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("POST /api/v1/tasks")]
    public async Task StageAndCreate_LostAckRetriesAndConflicts_CommitExactlyOnce()
    {
        using var crew = CrewClient("crew-a");
        var assetId = _assets[0].AssetId;
        var taskId = Guid.NewGuid();
        var photoOne = Guid.NewGuid();
        var photoTwo = Guid.NewGuid();

        var firstUpload = await StagePhotoAsync(crew, (taskId, photoOne), (assetId, "front.jpg", "image/jpeg", SampleJpegA));
        firstUpload.StatusCode.Should().Be(HttpStatusCode.Created, await firstUpload.Content.ReadAsStringAsync());
        var firstRef = await firstUpload.Content.ReadFromJsonAsync(AssetsJsonContext.Default.WorkTaskRequestPhoto);

        // Simulate lost upload ack and conflicting upload identity reuse.
        var retryUpload = await StagePhotoAsync(crew, (taskId, photoOne), (assetId, "front.jpg", "image/jpeg", SampleJpegA));
        retryUpload.StatusCode.Should().Be(HttpStatusCode.OK, await retryUpload.Content.ReadAsStringAsync());
        retryUpload.Headers.GetValues(AssetCommandHttp.OutcomeHeader).Should().Contain(AssetCommandOutcome.Duplicate);
        var retryRef = await retryUpload.Content.ReadFromJsonAsync(AssetsJsonContext.Default.WorkTaskRequestPhoto);
        retryRef!.PhotoId.Should().Be(firstRef!.PhotoId);
        retryRef.Sha256.Should().Be(firstRef.Sha256);
        retryRef.Status.Should().Be(WorkTaskRequestPhotoStatus.Ready);
        await AssertStageConflictsWriteNothingAsync(crew, (taskId, photoOne), assetId);

        (await StagePhotoAsync(crew, (taskId, photoTwo), (assetId, "side.png", "image/png", SamplePng)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var createRequest = AssetRequest(taskId, assetId, [photoOne, photoTwo]);
        (await PostCreateAsync(crew, createRequest)).StatusCode.Should().Be(HttpStatusCode.Created);
        var replayed = await PostCreateAsync(crew, createRequest);
        (await PostCreateAsync(crew, createRequest with { RequestPhotoIds = [photoOne] })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StagePhotoAsync(crew, (taskId, Guid.NewGuid()), (assetId, "late.jpg", "image/jpeg", SampleJpegB)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        replayed.StatusCode.Should().Be(HttpStatusCode.Created);
        var receipt = await replayed.Content.ReadFromJsonAsync(AssetsJsonContext.Default.WorkTaskCommandResponse);
        receipt!.Outcome.Should().Be(AssetCommandOutcome.Duplicate);
        receipt.Task.RequestPhotos!.Select(static photo => photo.PhotoId).Should().Equal(photoOne, photoTwo);
        await AssertSingleCommittedTaskWithPhotosAsync(crew, taskId, [photoOne, photoTwo]);
    }

    private async Task AssertStageConflictsWriteNothingAsync(HttpClient crew, (Guid TaskId, Guid PhotoId) ids, string assetId)
    {
        (await StagePhotoAsync(crew, ids, (assetId, "front.jpg", "image/jpeg", SampleJpegB))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StagePhotoAsync(crew, ids, (assetId, "other.jpg", "image/jpeg", SampleJpegA))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StagePhotoAsync(crew, ids, (_assets[1].AssetId, "front.jpg", "image/jpeg", SampleJpegA))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await AssetTestData.CountAsync(_fixture, "work_task_request_photos")).Should().Be(1);
    }

    private async Task AssertSingleCommittedTaskWithPhotosAsync(HttpClient crew, Guid taskId, Guid[] expectedPhotos)
    {
        (await AssetTestData.CountAsync(_fixture, "work_tasks")).Should().Be(1);
        (await AssetTestData.CountAsync(_fixture, "work_task_history")).Should().Be(1);
        (await TaskReceiptCountAsync()).Should().Be(1);
        (await AssetTestData.CountAsync(_fixture, "work_task_request_photos")).Should().Be(expectedPhotos.Length);
        var fetched = await crew.GetFromJsonAsync($"{TasksPath}/{taskId}", AssetsJsonContext.Default.WorkTask);
        fetched!.RequestPhotos!.Select(static photo => photo.PhotoId).Should().Equal(expectedPhotos);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/tasks")]
    public async Task CreateRequest_ConcurrentIdenticalRetries_AcceptOnceAndReplayDuplicate()
    {
        using var crew = CrewClient("crew-a");
        var assetId = _assets[0].AssetId;
        var taskId = Guid.NewGuid();
        var photoId = Guid.NewGuid();
        (await StagePhotoAsync(crew, (taskId, photoId), (assetId, "front.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var request = AssetRequest(taskId, assetId, [photoId]);

        var responses = await Task.WhenAll(PostCreateAsync(crew, request), PostCreateAsync(crew, request));

        responses.Should().OnlyContain(response => response.StatusCode == HttpStatusCode.Created);
        var outcomes = await Task.WhenAll(responses.Select(async response =>
            (await response.Content.ReadFromJsonAsync(AssetsJsonContext.Default.WorkTaskCommandResponse))!.Outcome));
        outcomes.Should().BeEquivalentTo([AssetCommandOutcome.Accepted, AssetCommandOutcome.Duplicate]);
        (await AssetTestData.CountAsync(_fixture, "work_tasks")).Should().Be(1);
        (await AssetTestData.CountAsync(_fixture, "work_task_history")).Should().Be(1);
        (await TaskReceiptCountAsync()).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("PUT /api/v1/tasks/{taskId}/request-photos/{photoId}")]
    [Endpoint("POST /api/v1/tasks")]
    public async Task CreateRequest_FaultInjectedDuringCreate_LeavesPhotosUnclaimedAndRecoverableOnRetry()
    {
        using var crew = CrewClient("crew-a");
        var assetId = _assets[0].AssetId;
        var taskId = Guid.NewGuid();
        var photoOne = Guid.NewGuid();
        var photoTwo = Guid.NewGuid();
        (await StagePhotoAsync(crew, (taskId, photoOne), (assetId, "one.jpg", "image/jpeg", SampleJpegA)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await StagePhotoAsync(crew, (taskId, photoTwo), (assetId, "two.png", "image/png", SamplePng)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var request = AssetRequest(taskId, assetId, [photoOne, photoTwo]);

        await InstallHistoryFaultTriggerAsync();
        try
        {
            (await PostCreateAsync(crew, request)).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            await AssertNoCommittedTaskAsync();
            (await AssetTestData.ScalarAsync(_fixture,
                $"SELECT count(*) FROM honua.work_task_request_photos WHERE status = 'ready' AND claimed_task_id IS NULL AND task_id = '{taskId}'"))
                .Should().Be(2L);
        }
        finally
        {
            await RemoveHistoryFaultTriggerAsync();
        }

        var recovered = await PostCreateAsync(crew, request);
        recovered.StatusCode.Should().Be(HttpStatusCode.Created, await recovered.Content.ReadAsStringAsync());
        var body = await recovered.Content.ReadFromJsonAsync(AssetsJsonContext.Default.WorkTaskCommandResponse);
        body!.Outcome.Should().Be(AssetCommandOutcome.Accepted);
        body.Task.RequestPhotos!.Select(static photo => photo.PhotoId).Should().Equal(photoOne, photoTwo);
        (await AssetTestData.ScalarAsync(_fixture,
            $"SELECT count(*) FROM honua.work_task_request_photos WHERE status = 'claimed' AND claimed_task_id = '{taskId}'"))
            .Should().Be(2L);
    }

    private Task InstallHistoryFaultTriggerAsync() => AssetTestData.ExecuteAsync(_fixture, """
        CREATE OR REPLACE FUNCTION honua.test_fail_history_insert() RETURNS trigger AS $$
        BEGIN
            RAISE EXCEPTION 'injected history write fault';
        END;
        $$ LANGUAGE plpgsql;
        CREATE TRIGGER trg_test_fail_history_insert
            BEFORE INSERT ON honua.work_task_history
            FOR EACH ROW EXECUTE FUNCTION honua.test_fail_history_insert();
        """);

    private Task RemoveHistoryFaultTriggerAsync() => AssetTestData.ExecuteAsync(_fixture, """
        DROP TRIGGER IF EXISTS trg_test_fail_history_insert ON honua.work_task_history;
        DROP FUNCTION IF EXISTS honua.test_fail_history_insert();
        """);

    private async Task AssertNoCommittedTaskAsync()
    {
        (await AssetTestData.CountAsync(_fixture, "work_tasks")).Should().Be(0);
        (await AssetTestData.CountAsync(_fixture, "work_task_history")).Should().Be(0);
        (await TaskReceiptCountAsync()).Should().Be(0);
    }

    private static WebAppFixture CreateAuthenticatedFixture() => new WebAppFixture()
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        })
        .ConfigureServices(services =>
        {
            services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, RlsClaimsTestAuthHandler>(RlsClaimsTestAuthHandler.SchemeName, _ => { })
                .AddPolicyScheme("TestOrApiKey", "Test or API key", options =>
                {
                    options.ForwardDefaultSelector = context => context.Request.Headers.ContainsKey("X-API-Key")
                        ? "ApiKey"
                        : RlsClaimsTestAuthHandler.SchemeName;
                });
            services.PostConfigureAll<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = "TestOrApiKey";
                options.DefaultChallengeScheme = "TestOrApiKey";
                options.DefaultScheme = "TestOrApiKey";
            });
        });

    private WorkTaskCreateRequest AssetRequest(Guid taskId, string assetId, Guid[]? photoIds = null) => new()
    {
        CommandId = Guid.NewGuid(),
        TaskId = taskId,
        ServiceId = WebAppFixture.TestServiceId,
        Type = WorkTaskType.Request,
        Title = "Repair " + assetId,
        Notes = "Observed crack in support post.",
        ProfileId = _profileId,
        AssetId = assetId,
        FormId = _form.FormId,
        RequestPhotoIds = photoIds,
    };

    private Task<HttpResponseMessage> PostCreateAsync(HttpClient client, WorkTaskCreateRequest request)
        => client.PostAsJsonAsync(TasksPath, request, AssetsJsonContext.Default.WorkTaskCreateRequest);

    private Task<HttpResponseMessage> StagePhotoAsync(
        HttpClient client,
        (Guid TaskId, Guid PhotoId) ids,
        (string AssetId, string Filename, string ContentType, byte[] Bytes) photo)
        => StagePhotoWithOverridesAsync(client, ids, (photo, null));

    private async Task<HttpResponseMessage> StagePhotoWithOverridesAsync(
        HttpClient client,
        (Guid TaskId, Guid PhotoId) ids,
        ((string AssetId, string Filename, string ContentType, byte[] Bytes) Photo, (long? ExpectedSize, string? ExpectedSha256)? Overrides) spec)
    {
        using var body = BuildPhotoForm(spec.Photo, spec.Overrides);
        return await client.PutAsync($"{TasksPath}/{ids.TaskId}/request-photos/{ids.PhotoId}", body);
    }

    private MultipartFormDataContent BuildPhotoForm(
        (string AssetId, string Filename, string ContentType, byte[] Bytes) photo,
        (long? ExpectedSize, string? ExpectedSha256)? overrides = null)
    {
        var body = new MultipartFormDataContent();
        try
        {
            AddField(body, "serviceId", WebAppFixture.TestServiceId);
            AddField(body, "profileId", _profileId.ToString("D"));
            AddField(body, "assetId", photo.AssetId);
            AddField(body, "expectedSizeBytes", (overrides?.ExpectedSize ?? photo.Bytes.Length).ToString(System.Globalization.CultureInfo.InvariantCulture));
            AddField(body, "sha256", overrides?.ExpectedSha256 ?? Sha256(photo.Bytes));
            AddFile(body, (photo.Filename, photo.ContentType, photo.Bytes));
            var result = body;
            body = null;
            return result;
        }
        finally
        {
            body?.Dispose();
        }
    }

    private static void AddField(MultipartFormDataContent body, string name, string value)
    {
        StringContent? field = new(value);
        try
        {
            body.Add(field, name);
            field = null;
        }
        finally
        {
            field?.Dispose();
        }
    }

    private static void AddFile(MultipartFormDataContent body, (string Filename, string ContentType, byte[] Bytes) spec)
    {
        ByteArrayContent? file = new(spec.Bytes);
        try
        {
            file.Headers.ContentType = new MediaTypeHeaderValue(spec.ContentType);
            body.Add(file, "file", spec.Filename);
            file = null;
        }
        finally
        {
            file?.Dispose();
        }
    }

    private HttpClient CrewClient(string user)
    {
        var client = _fixture.CreateClient();
        SetPrincipal(client, user, $"data-editor:{WebAppFixture.TestServiceId}");
        return client;
    }

    private static void SetPrincipal(HttpClient client, string user, string role)
    {
        client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.UserHeader, user);
        client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.RolesHeader, role);
    }

    private async Task<long> TaskReceiptCountAsync()
        => (long)(await AssetTestData.ScalarAsync(_fixture,
            "SELECT count(*) FROM honua.asset_command_receipts WHERE subject_kind = 'work_task'"))!;

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
