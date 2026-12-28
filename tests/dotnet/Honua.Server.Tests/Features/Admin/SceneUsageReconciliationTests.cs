// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Tests.Features.Admin;

// Proves GET /api/v1/admin/scenes/usage and /metrics stored-scene gauges reconcile in-flight/staged,
// active, superseded, abandoned, and reclaimed bytes across both a second replica sharing PostgreSQL
// and a full host restart without double-counting.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class SceneUsageReconciliationTests : IAsyncLifetime
{
    private const string AdminPassword = "scene-reconcile-admin-key";
    private const string UsagePath = "/api/v1/admin/scenes/usage";
    private const string ModelPath = "/api/v1/admin/scenes/ingest/model";
    private const string SampleObj = "v -5 0 -5\nv 5 0 -5\nv 5 0 5\nv -5 10 0\nf 1 2 4\nf 2 3 4\nf 3 1 4\n";

    private static readonly Regex StateGaugeRegex = new(
        @"^(?<metric>honua_scene_stored_(?:bytes|scenes))\{[^}]*state=""(?<state>[a-z_]+)""[^}]*\}\s+(?<value>[0-9eE.+\-]+)(?:\s+\d+)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly DirectoryInfo _keyRing = Directory.CreateDirectory(
        Path.Join(Path.GetTempPath(), $"scene-reconcile-keys-{Guid.NewGuid():N}"));
    private readonly string _outputRootA = Path.Join(Path.GetTempPath(), $"scene-reconcile-a-{Guid.NewGuid():N}");
    private readonly string _outputRootB = Path.Join(Path.GetTempPath(), $"scene-reconcile-b-{Guid.NewGuid():N}");

    private WebAppFixture _replicaA = null!;
    private WebAppFixture _replicaB = null!;

    public async Task InitializeAsync()
    {
        _replicaA = NewReplica(_outputRootA).UsePrivateDatabase();
        await _replicaA.InitializeAsync();
        _replicaB = NewReplica(_outputRootB).UseDatabaseOf(_replicaA.Postgres).ShareSchemaWith(_replicaA);
        await _replicaB.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _replicaB.DisposeAsync();
        await _replicaA.DisposeAsync();
        DeleteIfExists(_outputRootA);
        DeleteIfExists(_outputRootB);
        DeleteIfExists(_keyRing.FullName);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    [Endpoint("GET /metrics")]
    public async Task SceneUsageAndMetrics_ReconcileAllStatesAcrossRestartAndSecondReplica_WithoutDoubleCounting()
    {
        using var adminA = CreateAdminClient(_replicaA);
        using var adminB = CreateAdminClient(_replicaB);

        var expectedBeforeRestart = await SeedAllLifecycleStatesOnReplicaAAsync(adminA);

        // Verify Replica A and Replica B agree identically on /usage and /metrics without double-counting.
        AssertUsageMatches(await GetUsageAsync(adminA), expectedBeforeRestart);
        AssertUsageMatches(await GetUsageAsync(adminB), expectedBeforeRestart);
        await AssertMetricsReconcileAsync(_replicaA, adminA, expectedBeforeRestart);
        await AssertMetricsReconcileAsync(_replicaB, adminB, expectedBeforeRestart);

        // Publish another active scene on Replica B and restart Replica A completely.
        (await PostModelAsync(adminB, "reconcile-active-b")).StatusCode.Should().Be(HttpStatusCode.Created);
        var usageOnB = await GetUsageAsync(adminB);
        var activeBytesB = usageOnB.Storage.Active.Bytes - expectedBeforeRestart.Active.Bytes;
        activeBytesB.Should().BePositive();

        await _replicaA.RestartHostAsync();
        using var restartedAdminA = CreateAdminClient(_replicaA);

        var expectedAfterRestart = expectedBeforeRestart with
        {
            Active = new SceneStorageTotal(Jobs: 2, Bytes: expectedBeforeRestart.Active.Bytes + activeBytesB),
        };

        // Both restarted Replica A and live Replica B reconcile every state identically.
        AssertUsageMatches(await GetUsageAsync(restartedAdminA), expectedAfterRestart);
        AssertUsageMatches(await GetUsageAsync(adminB), expectedAfterRestart);
        await AssertMetricsReconcileAsync(_replicaA, restartedAdminA, expectedAfterRestart);
        await AssertMetricsReconcileAsync(_replicaB, adminB, expectedAfterRestart);
    }

    private async Task<ExpectedReconciliation> SeedAllLifecycleStatesOnReplicaAAsync(HttpClient adminA)
    {
        (await PostModelAsync(adminA, "reconcile-active-a")).StatusCode.Should().Be(HttpStatusCode.Created);
        var activeBytesA = (await GetUsageAsync(adminA)).Storage.Active.Bytes;
        activeBytesA.Should().BePositive();

        (await PostModelAsync(adminA, "reconcile-superseded")).StatusCode.Should().Be(HttpStatusCode.Created);
        var supersededBytes = (await GetUsageAsync(adminA)).Storage.Active.Bytes - activeBytesA;
        supersededBytes.Should().BePositive();
        await DeactivateAsync(_replicaA, "reconcile-superseded");

        var ledgerA = _replicaA.Services.GetRequiredService<ISceneJobLedger>();
        var limits = CreateReconcileLimits();
        const long abandonedBytes = 1234;
        const long reclaimedBytes = 5678;
        await RecordAbandonedLedgerJobAsync(ledgerA, new LedgerJobSpec(limits, abandonedBytes, "scenes/abandoned/1"));
        await RecordReclaimedLedgerJobAsync(ledgerA, new LedgerJobSpec(limits, reclaimedBytes, "scenes/reclaimed/1"));
        var inFlight = await SeedInFlightLedgerJobAsync(ledgerA, limits);

        return new ExpectedReconciliation
        {
            InFlight = inFlight,
            Active = new SceneStorageTotal(Jobs: 1, Bytes: activeBytesA),
            Superseded = new SceneStorageTotal(Jobs: 1, Bytes: supersededBytes),
            Abandoned = new SceneStorageTotal(Jobs: 1, Bytes: abandonedBytes),
            Reclaimed = new SceneStorageTotal(Jobs: 1, Bytes: reclaimedBytes),
        };
    }

    private static async Task<SceneInFlightUsage> SeedInFlightLedgerJobAsync(
        ISceneJobLedger ledger,
        SceneLedgerLimits limits)
    {
        const long inFlightSourceBytes = 4321;
        const long inFlightOutputBytes = 2468;
        var reservation = new SceneJobReservation
        {
            JobId = Guid.NewGuid(),
            DatasetId = Guid.NewGuid(),
            SourceKind = SceneSourceKind.Model,
            SourceBytes = inFlightSourceBytes,
        };
        (await ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None)).Should().BeNull();
        (await ledger.ReserveOutputAsync(
            new SceneOutputReservation(reservation.JobId, inFlightOutputBytes, Objects: 2)
            {
                AssetRoot = "/scenes/in-flight",
                StoragePrefix = "scenes/in-flight/1",
            },
            limits,
            CancellationToken.None)).Should().BeNull();
        return new SceneInFlightUsage(Jobs: 1, SourceBytes: inFlightSourceBytes, OutputBytes: inFlightOutputBytes);
    }

    private static SceneLedgerLimits CreateReconcileLimits() => new()
    {
        MaxJobs = 16,
        MaxInFlightBytes = 10_000_000,
        MaxJobDuration = TimeSpan.FromMinutes(5),
        JobLease = TimeSpan.FromMinutes(10),
    };

    private static async Task RecordAbandonedLedgerJobAsync(ISceneJobLedger ledger, LedgerJobSpec spec)
    {
        var jobId = await ReserveJobWithOutputAsync(ledger, spec);
        await ledger.CloseAsync(
            new SceneJobClosure(jobId, SceneJobOutcome.Failed, TimeSpan.FromMilliseconds(50)) { OutputReclaimed = false },
            CancellationToken.None);
    }

    private static async Task RecordReclaimedLedgerJobAsync(ISceneJobLedger ledger, LedgerJobSpec spec)
    {
        var jobId = await ReserveJobWithOutputAsync(ledger, spec);
        await ledger.CloseAsync(
            new SceneJobClosure(jobId, SceneJobOutcome.Failed, TimeSpan.FromMilliseconds(50)) { OutputReclaimed = true },
            CancellationToken.None);
    }

    private static async Task<Guid> ReserveJobWithOutputAsync(ISceneJobLedger ledger, LedgerJobSpec spec)
    {
        var reservation = new SceneJobReservation
        {
            JobId = Guid.NewGuid(),
            DatasetId = Guid.NewGuid(),
            SourceKind = SceneSourceKind.Model,
            SourceBytes = 256,
        };
        (await ledger.ReserveCapacityAsync(reservation, spec.Limits, CancellationToken.None)).Should().BeNull();
        (await ledger.ReserveOutputAsync(
            new SceneOutputReservation(reservation.JobId, spec.Bytes, Objects: 2)
            {
                AssetRoot = $"/scenes/{reservation.JobId:N}",
                StoragePrefix = spec.Prefix,
            },
            spec.Limits,
            CancellationToken.None)).Should().BeNull();
        return reservation.JobId;
    }

    private static void AssertUsageMatches(SceneUsageResponse actual, ExpectedReconciliation expected)
    {
        actual.InFlight.Should().Be(expected.InFlight);
        actual.Storage.Active.Should().Be(expected.Active);
        actual.Storage.Superseded.Should().Be(expected.Superseded);
        actual.Storage.Abandoned.Should().Be(expected.Abandoned);
        actual.Storage.Reclaimed.Should().Be(expected.Reclaimed);
        actual.Storage.StoredBytes.Should().Be(expected.StoredBytes);
    }

    private static async Task AssertMetricsReconcileAsync(
        WebAppFixture host,
        HttpClient adminClient,
        ExpectedReconciliation expected)
    {
        // Clear the process-wide gauge cache so this replica must sample PostgreSQL fresh.
        SceneJobMetrics.ReportUsage(null);
        var sampler = host.Services.GetServices<IHostedService>().OfType<SceneUsageSampler>().Single();
        await sampler.SampleAsync(CancellationToken.None);

        using var response = await adminClient.GetAsync("/metrics");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var gauges = ParseStateGauges(await response.Content.ReadAsStringAsync());

        gauges[("honua_scene_stored_bytes", "active")].Should().Be(expected.Active.Bytes);
        gauges[("honua_scene_stored_bytes", "superseded")].Should().Be(expected.Superseded.Bytes);
        gauges[("honua_scene_stored_bytes", "abandoned")].Should().Be(expected.Abandoned.Bytes);
        gauges[("honua_scene_stored_bytes", "in_flight")].Should().Be(expected.InFlight.OutputBytes);

        gauges[("honua_scene_stored_scenes", "active")].Should().Be(expected.Active.Jobs);
        gauges[("honua_scene_stored_scenes", "superseded")].Should().Be(expected.Superseded.Jobs);
        gauges[("honua_scene_stored_scenes", "abandoned")].Should().Be(expected.Abandoned.Jobs);
        gauges[("honua_scene_stored_scenes", "in_flight")].Should().Be(expected.InFlight.Jobs);

        var gaugeStoredSum = gauges[("honua_scene_stored_bytes", "active")]
            + gauges[("honua_scene_stored_bytes", "superseded")]
            + gauges[("honua_scene_stored_bytes", "abandoned")]
            + gauges[("honua_scene_stored_bytes", "in_flight")];
        gaugeStoredSum.Should().Be(expected.StoredBytes);
    }

    private static Dictionary<(string Metric, string State), long> ParseStateGauges(string exposition)
    {
        var result = new Dictionary<(string, string), long>();
        foreach (var rawLine in exposition.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = StateGaugeRegex.Match(rawLine.Trim());
            if (!match.Success)
            {
                continue;
            }

            var value = (long)double.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture);
            result[(match.Groups["metric"].Value, match.Groups["state"].Value)] = value;
        }

        return result;
    }

    private static async Task DeactivateAsync(WebAppFixture host, string sceneId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>();
        var record = await registry.GetBySceneIdAsync(sceneId);
        (await registry.DeactivateAsync(record!.DatasetId)).Should().BeTrue();
    }

    private static async Task<SceneUsageResponse> GetUsageAsync(HttpClient client)
        => (await client.GetFromJsonAsync<SceneUsageResponse>(UsagePath))!;

    private static HttpClient CreateAdminClient(WebAppFixture host)
        => host.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

    private static async Task<HttpResponseMessage> PostModelAsync(HttpClient client, string sceneId)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes(SampleObj)), "file", "tower.obj" },
            { new StringContent(sceneId), "sceneId" },
            { new StringContent("-157.8581"), "longitude" },
            { new StringContent("21.3069"), "latitude" },
        };
        return await client.PostAsync(ModelPath, form);
    }

    private WebAppFixture NewReplica(string outputRoot)
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("SceneGeneration:OutputRoot", outputRoot);
            })
            .ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IDataProtectionProvider>(
                _ => DataProtectionProvider.Create(_keyRing, builder => builder.SetApplicationName("Honua.Server")))));

    private static void DeleteIfExists(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private sealed record LedgerJobSpec(SceneLedgerLimits Limits, long Bytes, string Prefix);

    private sealed record ExpectedReconciliation
    {
        public required SceneInFlightUsage InFlight { get; init; }

        public required SceneStorageTotal Active { get; init; }

        public required SceneStorageTotal Superseded { get; init; }

        public required SceneStorageTotal Abandoned { get; init; }

        public required SceneStorageTotal Reclaimed { get; init; }

        public long StoredBytes => Active.Bytes + Superseded.Bytes + Abandoned.Bytes + InFlight.OutputBytes;
    }
}
