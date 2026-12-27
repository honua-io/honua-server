// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class SceneStorageReclaimTests : IAsyncLifetime
{
    private const string AdminPassword = "scene-reclaim-admin-key";
    private const string UsagePath = "/api/v1/admin/scenes/usage";
    private const string ModelPath = "/api/v1/admin/scenes/ingest/model";
    private const string SampleObj = "v -5 0 -5\nv 5 0 -5\nv 5 0 5\nv -5 10 0\nf 1 2 4\nf 2 3 4\nf 3 1 4\n";

    private static readonly SceneLedgerLimits Limits = new()
    {
        MaxJobs = 4,
        MaxInFlightBytes = 1000,
        MaxJobDuration = TimeSpan.FromMinutes(1),
        JobLease = TimeSpan.FromMinutes(2),
    };

    private readonly string _outputRoot = Path.Join(Path.GetTempPath(), $"scene-reclaim-{Guid.NewGuid():N}");
    private readonly RegistrationRendezvous _rendezvous = new();
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public SceneStorageReclaimTests()
        => _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .UsePrivateDatabase()
            .ConfigureServices(services =>
            {
                var registry = services.Last(descriptor => descriptor.ServiceType == typeof(ISceneRegistrationService));
                services.AddScoped<ISceneRegistrationService>(provider => new RendezvousRegistration(
                    (ISceneRegistrationService)registry.ImplementationFactory!(provider), _rendezvous));
            })
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("SceneGeneration:OutputRoot", _outputRoot);
            });

    private ISceneJobLedger Ledger => _fixture.Services.GetRequiredService<ISceneJobLedger>();

    private ICloudFileStorage Storage => _fixture.Services.GetRequiredService<ICloudFileStorage>();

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
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    public async Task IngestModel_TwoConcurrentWithOneSceneId_LoserLeavesNoStoredBytes()
    {
        _rendezvous.Expect(registrations: 2);

        var responses = await Task.WhenAll(PostModelAsync("raced-scene"), PostModelAsync("raced-scene"));

        _rendezvous.Arrived.Should().Be(2, "both ingests must finish their upload before either registers");
        responses.Select(response => response.StatusCode)
            .Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict]);
        var storage = (await GetUsageAsync()).Storage;
        storage.Active.Jobs.Should().Be(1);
        storage.Abandoned.Should().Be(new SceneStorageTotal(Jobs: 0, Bytes: 0));
        storage.Reclaimed.Jobs.Should().Be(1);
        storage.StoredBytes.Should().Be(storage.Active.Bytes);
        var winner = await FindSceneAsync("raced-scene");
        (await ListAsync("scenes/raced-scene"))
            .Should().NotBeEmpty().And.OnlyContain(key => key.StartsWith(winner.AssetStoragePrefix + "/", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Sweep_JobWhoseCloseWasLost_DeletesItsObjectsAndCountsThemReclaimed()
    {
        var reservation = Reservation();
        await Ledger.ReserveCapacityAsync(reservation, Limits, CancellationToken.None);
        var prefix = await StoreOutputAsync(reservation, "lost-close");
        await Ledger.ReserveCapacityAsync(reservation, Limits with { JobLease = TimeSpan.FromMilliseconds(1) }, CancellationToken.None);
        await Task.Delay(50);
        (await GetUsageAsync()).Storage.Abandoned.Jobs.Should().Be(1);

        (await CreateReclaimer().SweepAsync(CancellationToken.None)).Should().Be(1);

        (await ListAsync(prefix)).Should().BeEmpty();
        var storage = (await GetUsageAsync()).Storage;
        storage.Abandoned.Should().Be(new SceneStorageTotal(Jobs: 0, Bytes: 0));
        storage.Reclaimed.Jobs.Should().Be(1);
        storage.StoredBytes.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/scenes/{id:guid}")]
    public async Task Sweep_DeletedPublishedScene_DeletesItsObjectsAfterTheGrace()
    {
        var reservation = await StorePublishedSceneAsync("deleted");
        var prefix = ScenePrefix(reservation, "deleted");
        var grace = TimeSpan.FromHours(1);
        using var deleted = await _client.DeleteAsync($"/api/v1/admin/scenes/{reservation.DatasetId}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await CreateReclaimer(grace).SweepAsync(CancellationToken.None)).Should().Be(0);
        (await ListAsync(prefix)).Should().NotBeEmpty("a reader may have opened the scene just before it was deleted");
        (await GetUsageAsync()).Storage.Superseded.Jobs.Should().Be(1);

        await BackdateUnservedAsync(reservation.JobId);
        (await CreateReclaimer(grace).SweepAsync(CancellationToken.None)).Should().Be(1);
        (await ListAsync(prefix)).Should().BeEmpty();
        var storage = (await GetUsageAsync()).Storage;
        storage.Reclaimed.Jobs.Should().Be(1);
        storage.StoredBytes.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Sweep_PublishedSceneReactivatedWithinTheGrace_KeepsItsObjects()
    {
        var reservation = await StorePublishedSceneAsync("reactivated");
        await UpdateStatusAsync(reservation.DatasetId, SceneDatasetStatus.Inactive);
        (await CreateReclaimer(TimeSpan.FromHours(1)).SweepAsync(CancellationToken.None)).Should().Be(0);
        (await IsTrackedAsUnservedAsync(reservation.JobId)).Should().BeTrue();

        await UpdateStatusAsync(reservation.DatasetId, SceneDatasetStatus.Active);

        (await CreateReclaimer().SweepAsync(CancellationToken.None)).Should().Be(0);
        (await ListAsync(ScenePrefix(reservation, "reactivated"))).Should().NotBeEmpty();
    }

    [IntegrationTheory]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    [InlineData(SceneDatasetStatus.Active)]
    [InlineData(SceneDatasetStatus.ValidationFailed)]
    public async Task Sweep_PublishedSceneThatWasNotDeleted_KeepsItsObjects(SceneDatasetStatus status)
    {
        var reservation = await StorePublishedSceneAsync("kept");
        await UpdateStatusAsync(reservation.DatasetId, status);

        (await CreateReclaimer().SweepAsync(CancellationToken.None)).Should().Be(0);

        (await ListAsync(ScenePrefix(reservation, "kept"))).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Sweep_DeletedSceneWhoseOutputAnotherSceneServes_KeepsItsObjects()
    {
        var reservation = await StorePublishedSceneAsync("shared");
        var prefix = ScenePrefix(reservation, "shared");
        await RegisterAsync(Reservation(), "shared-copy", prefix);
        await UpdateStatusAsync(reservation.DatasetId, SceneDatasetStatus.Inactive);

        (await CreateReclaimer().SweepAsync(CancellationToken.None)).Should().Be(0);

        (await ListAsync(prefix)).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Sweep_FailedJobWhoseSceneWasDeactivated_DeletesItsObjects()
    {
        var reservation = Reservation();
        await Ledger.ReserveCapacityAsync(reservation, Limits, CancellationToken.None);
        var prefix = await StoreOutputAsync(reservation, "compensated");
        await RegisterAsync(reservation, "compensated", prefix);
        await using (var scope = _fixture.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>().DeactivateAsync(reservation.DatasetId);
        }

        await Ledger.CloseAsync(new SceneJobClosure(reservation.JobId, SceneJobOutcome.Failed, RunTime: null), CancellationToken.None);

        (await CreateReclaimer().SweepAsync(CancellationToken.None)).Should().Be(1);
        (await ListAsync(prefix)).Should().BeEmpty();
        (await GetUsageAsync()).Storage.Reclaimed.Jobs.Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Sweep_ReclaimedStorage_IsRefusedToEveryLaterScene()
    {
        var reservation = await StoreCompensatedFailureAsync("reclaimed");

        (await CreateReclaimer().SweepAsync(CancellationToken.None)).Should().Be(1);

        var reactivate = async () => await UpdateStatusAsync(reservation.DatasetId, SceneDatasetStatus.Active);
        await reactivate.Should().ThrowAsync<SceneStorageReclaimedException>();
        var reuse = async () => await RegisterAsync(Reservation(), "reclaimed-again", ScenePrefix(reservation, "reclaimed"));
        await reuse.Should().ThrowAsync<SceneStorageReclaimedException>();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Claim_SceneRegisteredAfterTheOutputWasListed_KeepsItsObjects()
    {
        var reservation = Reservation();
        await Ledger.ReserveCapacityAsync(reservation, Limits, CancellationToken.None);
        var prefix = await StoreOutputAsync(reservation, "late-register");
        await Ledger.CloseAsync(new SceneJobClosure(reservation.JobId, SceneJobOutcome.Failed, RunTime: null), CancellationToken.None);
        (await Ledger.ListReclaimableOutputAsync(TimeSpan.Zero, maxRows: 10, CancellationToken.None))
            .Should().ContainSingle(output => output.JobId == reservation.JobId);

        await RegisterAsync(reservation, "late-register", prefix);

        (await Ledger.TryClaimUnservedOutputAsync(reservation.JobId, TimeSpan.Zero, CancellationToken.None)).Should().BeFalse();
        (await CreateReclaimer().SweepAsync(CancellationToken.None)).Should().Be(0);
        (await ListAsync(prefix)).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Sweep_OutputUnservedOnlyRecently_WaitsForTheGraceFromWhenItStoppedBeingServed()
    {
        var reservation = await StoreCompensatedFailureAsync("recent");
        var prefix = ScenePrefix(reservation, "recent");
        await ExecuteSqlAsync(
            "UPDATE honua.scene_job_ledger SET closed_at = clock_timestamp() - interval '3 days' WHERE job_id = @job_id",
            reservation.JobId);

        (await CreateReclaimer(TimeSpan.FromHours(1)).SweepAsync(CancellationToken.None)).Should().Be(0);
        (await ListAsync(prefix)).Should().NotBeEmpty();

        await BackdateUnservedAsync(reservation.JobId);
        (await CreateReclaimer(TimeSpan.FromHours(1)).SweepAsync(CancellationToken.None)).Should().Be(1);
        (await ListAsync(prefix)).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Sweep_OutputServedAgain_RestartsItsGrace()
    {
        var reservation = await StoreCompensatedFailureAsync("served-again");
        (await CreateReclaimer(TimeSpan.FromHours(1)).SweepAsync(CancellationToken.None)).Should().Be(0);
        (await IsTrackedAsUnservedAsync(reservation.JobId)).Should().BeTrue();
        await BackdateUnservedAsync(reservation.JobId);

        await UpdateStatusAsync(reservation.DatasetId, SceneDatasetStatus.Active);
        (await IsTrackedAsUnservedAsync(reservation.JobId)).Should().BeFalse();
        await UpdateStatusAsync(reservation.DatasetId, SceneDatasetStatus.Inactive);

        (await CreateReclaimer(TimeSpan.FromHours(1)).SweepAsync(CancellationToken.None)).Should().Be(0);
        (await ListAsync(ScenePrefix(reservation, "served-again"))).Should().NotBeEmpty();
    }

    private SceneStorageReclaimer CreateReclaimer(TimeSpan? grace = null)
        => new(Ledger, TimeProvider.System, NullLogger<SceneStorageReclaimer>.Instance) { Storage = Storage, Grace = grace ?? TimeSpan.Zero };

    private static string ScenePrefix(SceneJobReservation reservation, string sceneId)
        => $"scenes/{sceneId}/{reservation.DatasetId:N}";

    private async Task<SceneJobReservation> StorePublishedSceneAsync(string sceneId)
    {
        var reservation = Reservation();
        await Ledger.ReserveCapacityAsync(reservation, Limits, CancellationToken.None);
        await RegisterAsync(reservation, sceneId, await StoreOutputAsync(reservation, sceneId));
        await Ledger.CloseAsync(new SceneJobClosure(reservation.JobId, SceneJobOutcome.Published, RunTime: null), CancellationToken.None);
        return reservation;
    }

    private async Task BackdateUnservedAsync(Guid jobId)
        => await ExecuteSqlAsync(
            "UPDATE honua.scene_job_ledger SET unserved_since = clock_timestamp() - interval '2 hours' WHERE job_id = @job_id",
            jobId);

    // A job whose registration committed, was rolled back by deactivating the scene, and then failed.
    private async Task<SceneJobReservation> StoreCompensatedFailureAsync(string sceneId)
    {
        var reservation = Reservation();
        await Ledger.ReserveCapacityAsync(reservation, Limits, CancellationToken.None);
        var prefix = await StoreOutputAsync(reservation, sceneId);
        await RegisterAsync(reservation, sceneId, prefix);
        await UpdateStatusAsync(reservation.DatasetId, SceneDatasetStatus.Inactive);
        await Ledger.CloseAsync(new SceneJobClosure(reservation.JobId, SceneJobOutcome.Failed, RunTime: null), CancellationToken.None);
        return reservation;
    }

    private async Task UpdateStatusAsync(Guid datasetId, SceneDatasetStatus status)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>();
        var record = await registry.GetAsync(datasetId);
        await registry.UpdateAsync(record! with { Status = status });
    }

    private async Task<object?> ExecuteSqlAsync(string sql, Guid jobId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        await using var connection = await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>()
            .OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "job_id";
        parameter.Value = jobId;
        command.Parameters.Add(parameter);
        return await command.ExecuteScalarAsync();
    }

    private async Task<bool> IsTrackedAsUnservedAsync(Guid jobId)
        => (bool)(await ExecuteSqlAsync(
            "SELECT unserved_since IS NOT NULL FROM honua.scene_job_ledger WHERE job_id = @job_id", jobId))!;

    private static SceneJobReservation Reservation()
        => new() { JobId = Guid.NewGuid(), DatasetId = Guid.NewGuid(), SourceKind = SceneSourceKind.Model, SourceBytes = 1 };

    private async Task<string> StoreOutputAsync(SceneJobReservation reservation, string sceneId)
    {
        var prefix = $"scenes/{sceneId}/{reservation.DatasetId:N}";
        foreach (var name in new[] { "tileset.json", "0.glb" })
        {
            await using var content = new MemoryStream(Encoding.UTF8.GetBytes(name));
            var stored = await Storage.UploadAsync(new FileUploadRequest
            {
                Content = content,
                FileName = name,
                ContentType = "application/octet-stream",
                ObjectKeyOverride = $"{prefix}/{name}",
            });
            stored.Success.Should().BeTrue();
        }

        var output = new SceneOutputReservation(reservation.JobId, Bytes: 20, Objects: 2)
        {
            AssetRoot = $"/scenes/{sceneId}",
            StoragePrefix = prefix,
        };
        (await Ledger.ReserveOutputAsync(output, Limits, CancellationToken.None)).Should().BeNull();
        return prefix;
    }

    private async Task RegisterAsync(SceneJobReservation reservation, string sceneId, string prefix)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>().RegisterAsync(new SceneDatasetRecord
        {
            DatasetId = reservation.DatasetId,
            Id = sceneId,
            Name = sceneId,
            AssetRoot = $"/scenes/{sceneId}",
            AssetStoragePrefix = prefix,
            CreatedBy = "test",
        });
    }

    private async Task<SceneDatasetRecord> FindSceneAsync(string sceneId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var record = await scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>().GetBySceneIdAsync(sceneId);
        return record!;
    }

    private async Task<IReadOnlyList<string>> ListAsync(string prefix)
        => (await Storage.ListFilesAsync(prefix, int.MaxValue, includeMetadata: false)).Select(file => file.FileId).ToArray();

    private async Task<SceneUsageResponse> GetUsageAsync()
        => (await _client.GetFromJsonAsync<SceneUsageResponse>(UsagePath))!;

    private async Task<HttpResponseMessage> PostModelAsync(string sceneId)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes(SampleObj)), "file", "tower.obj" },
            { new StringContent(sceneId), "sceneId" },
            { new StringContent("-157.8581"), "longitude" },
            { new StringContent("21.3069"), "latitude" },
        };
        return await _client.PostAsync(ModelPath, form);
    }
}
