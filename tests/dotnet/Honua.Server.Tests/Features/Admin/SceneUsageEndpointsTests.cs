// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class SceneUsageEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "scene-usage-admin-key";
    private const string UsagePath = "/api/v1/admin/scenes/usage";
    private const string ModelPath = "/api/v1/admin/scenes/ingest/model";
    private const string SampleObj = "v -5 0 -5\nv 5 0 -5\nv 5 0 5\nv -5 10 0\nf 1 2 4\nf 2 3 4\nf 3 1 4\n";

    private readonly string _outputRoot = Path.Join(Path.GetTempPath(), $"scene-usage-{Guid.NewGuid():N}");
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public SceneUsageEndpointsTests()
        => _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .UsePrivateDatabase()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("SceneGeneration:OutputRoot", _outputRoot);
                builder.UseSetting("SceneGeneration:EnableExperimentalAsyncJobs", "true");
            });

    private SceneBudgetOptions Budgets
        => _fixture.Services.GetRequiredService<IOptions<SceneGenerationServerOptions>>().Value.Budgets;

    private ISceneJobLedger Ledger => _fixture.Services.GetRequiredService<ISceneJobLedger>();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        if (Directory.Exists(_outputRoot))
        {
            Directory.Delete(_outputRoot, recursive: true);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task GetUsage_PublishThenRetryThenDeactivate_CountsStoredBytesOnce()
    {
        (await PostModelAsync("usage-scene")).StatusCode.Should().Be(HttpStatusCode.Created);
        var published = await GetUsageAsync();
        published.Storage.Active.Jobs.Should().Be(1);
        published.Storage.Active.Bytes.Should().BePositive();
        published.Storage.StoredBytes.Should().Be(published.Storage.Active.Bytes);
        published.InFlight.Jobs.Should().Be(0);
        published.Limits.MaxAdmittedJobs.Should().Be(8);
        published.Limits.MaxPreparationDurationSeconds.Should().Be(15 * 60);

        (await PostModelAsync("usage-scene")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await GetUsageAsync()).Storage.StoredBytes.Should().Be(published.Storage.StoredBytes);

        await DeactivateAsync("usage-scene");
        var deactivated = await GetUsageAsync();
        deactivated.Storage.Active.Jobs.Should().Be(0);
        deactivated.Storage.Superseded.Bytes.Should().Be(published.Storage.Active.Bytes);
        deactivated.Storage.StoredBytes.Should().Be(published.Storage.StoredBytes);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task GetUsage_WithoutCredentials_IsUnauthorized()
    {
        using var anonymous = _fixture.CreateClient();
        using var response = await anonymous.GetAsync("/api/v1/admin/scenes/usage");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_OutputOverLimit_Returns413WithTheLimit()
    {
        Budgets.MaxOutputBytes = 16;
        await AssertLimitAsync(
            await PostModelAsync("too-large"), HttpStatusCode.RequestEntityTooLarge,
            SceneGenerationErrorCodes.OutputLimitExceeded, "output_bytes");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_PastItsDuration_Returns422WithTheLimit()
    {
        Budgets.MaxJobDuration = TimeSpan.FromTicks(1);
        await AssertLimitAsync(
            await PostModelAsync("too-slow"), HttpStatusCode.UnprocessableEntity,
            SceneGenerationErrorCodes.DurationLimitExceeded, "job_duration_seconds");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_DeploymentStorageFull_Returns507WithTheLimit()
    {
        Budgets.MaxStoredBytes = 16;
        await AssertLimitAsync(
            await PostModelAsync("no-space"), HttpStatusCode.InsufficientStorage,
            SceneGenerationErrorCodes.StorageExhausted, "stored_bytes");
        (await GetUsageAsync()).Storage.StoredBytes.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_SynchronousRequestWhileTheDeploymentIsFull_Returns429UntilTheJobCloses()
    {
        Budgets.MaxDeploymentJobs = 1;
        var other = Reservation(sourceBytes: 5);
        (await Ledger.ReserveCapacityAsync(other, Budgets.ToLedgerLimits(), CancellationToken.None)).Should().BeNull();

        var refused = await PostModelAsync("busy");
        refused.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(5));
        await AssertLimitAsync(
            refused, HttpStatusCode.TooManyRequests, SceneGenerationErrorCodes.CapacityExhausted, "deployment_jobs");

        await Ledger.CloseAsync(new SceneJobClosure(other.JobId, SceneJobOutcome.Failed, RunTime: null), CancellationToken.None);
        (await PostModelAsync("busy")).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/jobs/{jobId}")]
    public async Task GetJob_StoppedByALimit_CarriesTheLimit()
    {
        Budgets.MaxOutputBytes = 16;
        using var accepted = await PostModelAsync("async-too-large", ("async", "true"));
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);

        SceneJobStatusResponse? job = null;
        for (var attempt = 0; attempt < 100 && job?.Status is not "failed"; attempt++)
        {
            await Task.Delay(50);
            job = await _client.GetFromJsonAsync<SceneJobStatusResponse>(accepted.Headers.Location);
        }

        job!.Status.Should().Be("failed");
        job.ErrorCode.Should().Be(SceneGenerationErrorCodes.OutputLimitExceeded);
        job.Limit.Should().NotBeNull();
        job.Limit!.Name.Should().Be("output_bytes");
        job.Limit.Maximum.Should().Be(16);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_ConcurrentReservations_NeverPassTheDeploymentLimits()
    {
        var limits = Limits(maxJobs: 3, maxStoredBytes: 100);
        var reservations = Enumerable.Range(0, 12).Select(_ => Reservation(sourceBytes: 1)).ToArray();

        var refusals = await Task.WhenAll(reservations.Select(
            reservation => Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None)));
        var admitted = reservations.Where((_, index) => refusals[index] is null).ToArray();
        admitted.Should().HaveCount(3);

        var outputs = await Task.WhenAll(admitted.Select(
            reservation => Ledger.ReserveOutputAsync(Output(reservation.JobId, bytes: 40), limits, CancellationToken.None)));
        outputs.Count(refusal => refusal is null).Should().Be(2);
        outputs.Single(refusal => refusal is not null)!.Limit.Should().Be(SceneLimit.StoredBytes);

        var usage = await GetUsageAsync();
        usage.InFlight.Should().Be(new SceneInFlightUsage(Jobs: 3, SourceBytes: 3, OutputBytes: 80));
        usage.Storage.StoredBytes.Should().Be(80);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_ReplayedReservationAndClose_CountOnce()
    {
        var limits = Limits(maxJobs: 1);
        var reservation = Reservation(sourceBytes: 9);
        (await Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None)).Should().BeNull();
        (await Ledger.ReserveCapacityAsync(reservation with { SourceBytes = 4 }, limits, CancellationToken.None)).Should().BeNull();
        (await GetUsageAsync()).InFlight.Should().Be(new SceneInFlightUsage(Jobs: 1, SourceBytes: 4, OutputBytes: 0));

        await Ledger.ReserveOutputAsync(Output(reservation.JobId, bytes: 30), limits, CancellationToken.None);
        await Ledger.CloseAsync(new SceneJobClosure(reservation.JobId, SceneJobOutcome.Failed, TimeSpan.FromSeconds(1)), CancellationToken.None);
        await Ledger.CloseAsync(
            new SceneJobClosure(reservation.JobId, SceneJobOutcome.Cancelled, RunTime: null) { OutputReclaimed = true },
            CancellationToken.None);

        var usage = await GetUsageAsync();
        usage.InFlight.Jobs.Should().Be(0);
        usage.Storage.Abandoned.Should().Be(new SceneStorageTotal(Jobs: 1, Bytes: 30));
        usage.Storage.Reclaimed.Jobs.Should().Be(0);

        var reopen = () => Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None);
        await reopen.Should().ThrowAsync<InvalidOperationException>();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_ExpiredLease_FreesCapacityAndCannotReserveOutput()
    {
        var limits = Limits(maxJobs: 1);
        var crashed = Reservation(sourceBytes: 1);
        await Ledger.ReserveCapacityAsync(crashed, limits with { JobLease = TimeSpan.FromMilliseconds(1) }, CancellationToken.None);
        await Task.Delay(50);

        (await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 1), limits, CancellationToken.None)).Should().BeNull();
        var refusal = await Ledger.ReserveOutputAsync(Output(crashed.JobId, bytes: 1), limits, CancellationToken.None);
        refusal!.Limit.Should().Be(SceneLimit.JobDuration);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_QueuedJobLeaseLapsedAndSlotTaken_RefusesTheRenewal()
    {
        var limits = Limits(maxJobs: 1);
        var queued = Reservation(sourceBytes: 1);
        await Ledger.ReserveCapacityAsync(queued, limits with { JobLease = TimeSpan.FromMilliseconds(1) }, CancellationToken.None);
        await Task.Delay(50);
        (await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 1), limits, CancellationToken.None)).Should().BeNull();

        var renewal = await Ledger.ReserveCapacityAsync(queued, limits, CancellationToken.None);

        renewal!.Limit.Should().Be(SceneLimit.DeploymentJobs);
        renewal.Code.Should().Be(SceneGenerationErrorCodes.CapacityExhausted);
        (await GetUsageAsync()).InFlight.Jobs.Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task GetUsage_JobCrashedAfterRegistration_CountsTheSceneAsActiveOnce()
    {
        var reservation = Reservation(sourceBytes: 3);
        var limits = Limits(maxJobs: 4);
        await Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None);
        var output = Output(reservation.JobId, bytes: 70);
        await Ledger.ReserveOutputAsync(output, limits, CancellationToken.None);
        await RegisterAsync(reservation.DatasetId, "crashed-after-registration", output.AssetRoot);
        await RegisterAsync(Guid.NewGuid(), "registered-outside-the-ledger", "/scenes/other");

        var usage = await GetUsageAsync();

        usage.InFlight.Jobs.Should().Be(0);
        usage.Storage.Active.Should().Be(new SceneStorageTotal(Jobs: 1, Bytes: 70));
        usage.Storage.StoredBytes.Should().Be(70);
        usage.UnmeteredScenes.Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_InFlightBytes_AreRetryableOnlyWhenTheSourceCanEverFit()
    {
        var limits = Limits(maxJobs: 10) with { MaxInFlightBytes = 100 };
        (await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 60), limits, CancellationToken.None)).Should().BeNull();

        var busy = await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 41), limits, CancellationToken.None);
        busy!.Limit.Should().Be(SceneLimit.DeploymentInFlightBytes);
        busy.Code.Should().Be(SceneGenerationErrorCodes.CapacityExhausted);

        var neverFits = await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 101), limits, CancellationToken.None);
        neverFits!.Limit.Should().Be(SceneLimit.DeploymentInFlightBytes);
        neverFits.Code.Should().Be(SceneGenerationErrorCodes.SourceTooLarge);
        (await GetUsageAsync()).InFlight.SourceBytes.Should().Be(60);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_PartialRollback_CountsOnlyTheRemainingOutput()
    {
        var limits = Limits(maxJobs: 1);
        var reservation = Reservation(sourceBytes: 1);
        await Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None);
        await Ledger.ReserveOutputAsync(Output(reservation.JobId, bytes: 90), limits, CancellationToken.None);

        await Ledger.CloseAsync(
            new SceneJobClosure(reservation.JobId, SceneJobOutcome.Failed, RunTime: null)
            {
                OutputRemaining = new SceneUsageTotal(Count: 1, Bytes: 12)
            },
            CancellationToken.None);

        (await GetUsageAsync()).Storage.Abandoned.Should().Be(new SceneStorageTotal(Jobs: 1, Bytes: 12));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_SourceNoInstanceCanHold_Returns413NotARetry()
    {
        Budgets.MaxAdmittedBytes = 16;
        await AssertLimitAsync(
            await PostModelAsync("never-fits"), HttpStatusCode.RequestEntityTooLarge,
            SceneGenerationErrorCodes.SourceTooLarge, "admitted_bytes");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/citygml")]
    public async Task IngestCityGml_OutputOverLimit_Returns413WithTheLimit()
    {
        Budgets.MaxOutputBytes = 16;
        await AssertLimitAsync(
            await PostFileAsync("ingest/citygml", CityGmlSceneFixtures.SingleBuildingGeographic(), "building.gml"),
            HttpStatusCode.RequestEntityTooLarge, SceneGenerationErrorCodes.OutputLimitExceeded, "output_bytes");
    }

    [IntegrationTheory]
    [InlineData("3d-tiles")]
    [InlineData("copc")]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task IngestPointCloud_OverPointLimit_Returns413WithTheLimit(string servingFormat)
    {
        Budgets.MaxPointCount = 2;
        var isCopc = servingFormat == "copc";
        var source = isCopc
            ? await File.ReadAllBytesAsync(RepositoryPaths.Resolve(
                "tests", "dotnet", "Honua.Worker.Gdal.Tests", "Fixtures", "PointCloudProof", "genuine-7.copc.laz"))
            : PointCloudSceneFixtures.ColoredGridGeographic();

        await AssertLimitAsync(
            await PostFileAsync("ingest/pointcloud", source, "points.las", ("servingFormat", servingFormat)),
            HttpStatusCode.RequestEntityTooLarge, SceneGenerationErrorCodes.PointLimitExceeded, "point_count");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/generate")]
    public async Task Generate_OutputOverLimit_Returns413WithTheLimit()
    {
        Budgets.MaxOutputBytes = 16;
        await AssertLimitAsync(
            await _client.PostAsJsonAsync(
                "/api/v1/admin/scenes/generate", new GenerateSceneRequest { LayerId = 1, SceneId = "generated-too-large" }),
            HttpStatusCode.RequestEntityTooLarge, SceneGenerationErrorCodes.OutputLimitExceeded, "output_bytes");
    }

    private async Task<HttpResponseMessage> PostFileAsync(
        string route, byte[] source, string fileName, params (string Key, string Value)[] fields)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(source), "file", fileName } };
        foreach (var (key, value) in fields)
        {
            form.Add(new StringContent(value), key);
        }

        return await _client.PostAsync($"/api/v1/admin/scenes/{route}", form);
    }

    private static SceneJobReservation Reservation(long sourceBytes)
        => new(Guid.NewGuid(), Guid.NewGuid(), SceneSourceKind.Model, sourceBytes);

    private static SceneOutputReservation Output(Guid jobId, long bytes)
        => new(jobId, bytes, Objects: 1) { AssetRoot = $"/scenes/{jobId:N}", StoragePrefix = $"scenes/{jobId:N}" };

    private static SceneLedgerLimits Limits(int maxJobs, long? maxStoredBytes = null) => new()
    {
        MaxJobs = maxJobs,
        MaxInFlightBytes = 1000,
        MaxStoredBytes = maxStoredBytes,
        MaxJobDuration = TimeSpan.FromMinutes(1),
        JobLease = TimeSpan.FromMinutes(2),
    };

    private async Task RegisterAsync(Guid datasetId, string sceneId, string assetRoot)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>().RegisterAsync(new SceneDatasetRecord
        {
            DatasetId = datasetId,
            Id = sceneId,
            Name = sceneId,
            AssetRoot = assetRoot,
            CreatedBy = "test",
        });
    }

    private async Task DeactivateAsync(string sceneId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>();
        var record = await registry.GetBySceneIdAsync(sceneId);
        (await registry.DeactivateAsync(record!.DatasetId)).Should().BeTrue();
    }

    private async Task<SceneUsageResponse> GetUsageAsync()
        => (await _client.GetFromJsonAsync<SceneUsageResponse>(UsagePath))!;

    private async Task<HttpResponseMessage> PostModelAsync(string sceneId, params (string Key, string Value)[] extra)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes(SampleObj)), "file", "tower.obj" },
            { new StringContent(sceneId), "sceneId" },
            { new StringContent("-157.8581"), "longitude" },
            { new StringContent("21.3069"), "latitude" },
        };
        foreach (var (key, value) in extra)
        {
            form.Add(new StringContent(value), key);
        }

        return await _client.PostAsync(ModelPath, form);
    }

    private static async Task AssertLimitAsync(
        HttpResponseMessage response, HttpStatusCode status, string code, string limitName)
    {
        response.StatusCode.Should().Be(status);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("code").GetString().Should().Be(code);
        problem.RootElement.GetProperty("retryable").GetBoolean()
            .Should().Be(status == HttpStatusCode.TooManyRequests);
        problem.RootElement.GetProperty("limit").GetProperty("name").GetString().Should().Be(limitName);
        problem.RootElement.GetProperty("limit").GetProperty("maximum").GetInt64().Should().BeGreaterThanOrEqualTo(0);
    }
}
