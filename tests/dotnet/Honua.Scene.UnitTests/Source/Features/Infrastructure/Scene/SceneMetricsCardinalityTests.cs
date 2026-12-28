// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed partial class SceneMetricsCardinalityTests : IDisposable
{
    private const string SentinelSceneId = "tenant-secret-scene-42";
    private const string SentinelTenant = "tenant-secret-org";
    private const string SentinelToken = "privtoken-deadbeef99";
    private const string SentinelSignedUrl = "https://signed.example.test/bucket/secret?X-Amz-Signature=deadbeef";
    private const string SampleObj = "v -5 0 -5\nv 5 0 -5\nv 5 0 5\nv -5 10 0\nf 1 2 4\nf 2 3 4\nf 3 1 4\n";

    private static readonly string[] ExpectedInstruments =
    [
        "honua_scene_limit_rejections_total",
        "honua_scene_jobs_finished_total",
        "honua_scene_job_duration_ms",
        "honua_scene_job_staged_bytes",
        "honua_scene_job_peak_scratch_bytes",
        "honua_scene_validation_total",
        "honua_scene_validation_duration_ms",
        "honua_scene_tiling_cpu_ms",
        "honua_scene_source_bytes_total",
        "honua_scene_published_bytes_total",
        "honua_scene_published_objects_total",
        "honua_scene_stored_bytes",
        "honua_scene_stored_scenes",
        "honua_scene_origin_requests_total",
        "honua_scene_origin_bytes_total",
        "honua_scene_egress_bytes_total",
        "honua_scene_cache_responses_total",
    ];

    private readonly string _root = Path.Join(Path.GetTempPath(), $"honua-scene-metrics-{Guid.NewGuid():N}");

    public SceneMetricsCardinalityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [UnitTest]
    public async Task AllSceneMetrics_OnlyEmitClosedEnumLabels_NeverSensitiveOrUserInputs()
    {
        using var capture = new SceneMetricCapture();

        await ExerciseJobPipelineAsync();
        await ExerciseOriginAndHydrationAsync();
        ExerciseDeliveryMetrics();
        await SampleStoredUsageAsync();
        capture.RecordObservableInstruments();

        capture.Instruments.Should().Contain(ExpectedInstruments);
        AssertLabelsWithinClosedVocabulary(capture.Snapshot());
    }

    [UnitTest]
    public async Task SceneObjectOriginReader_RangeReadWithoutRangeReader_RecordsOriginReadAmplificationBytes()
    {
        using var capture = new SceneMetricCapture();
        var store = new PinnedSceneObjectStore { DownloadsCannotSeek = true };
        store.Put("scenes/demo/tiles/0.glb", Enumerable.Range(0, 128).Select(index => (byte)index).ToArray());

        var reader = new SceneObjectOriginReader(
            Options.Create(new SceneObjectOriginOptions { MaxRangeReadBytes = 256 }),
            NullLogger<SceneObjectOriginReader>.Instance,
            store);
        var scene = new SceneDataset
        {
            Id = "demo",
            Name = "Demo",
            AssetRoot = Path.Join(_root, "demo-missing"),
            AssetStoragePrefix = "scenes/demo",
        };

        var metadata = await reader.GetMetadataAsync(scene, "tiles/0.glb");
        metadata.Should().NotBeNull();
        await using (var read = await reader.OpenReadAsync(scene, metadata!, new SceneByteRange(start: 40, length: 24)))
        {
            read.Status.Should().Be(SceneObjectAssetReadStatus.Found);
            using var sink = new MemoryStream();
            await read.Content!.CopyToAsync(sink);
            sink.Length.Should().Be(24);
        }

        capture.SumLong("honua_scene_origin_requests_total", ("origin", "object_store"), ("operation", "metadata"), ("outcome", "ok"))
            .Should().BeGreaterThanOrEqualTo(1);
        capture.SumLong("honua_scene_origin_requests_total", ("origin", "object_store"), ("operation", "range_read"), ("outcome", "ok"))
            .Should().BeGreaterThanOrEqualTo(1);
        capture.SumLong("honua_scene_origin_bytes_total", ("origin", "object_store"), ("operation", "range_read"), ("outcome", "ok"))
            .Should().BeGreaterThanOrEqualTo(64, "skipped 40 bytes + delivered 24 bytes are both counted as origin read bytes");
    }

    [UnitTest]
    public async Task SceneAssetHydrator_RecordsMissHitBypassAndOriginBytes()
    {
        using var capture = new SceneMetricCapture();
        var store = new PinnedSceneObjectStore();
        store.Put("scenes/hydrate/rev1/.honua-manifest", Encoding.UTF8.GetBytes("tileset.json\n"));
        store.Put("scenes/hydrate/rev1/tileset.json", Encoding.UTF8.GetBytes("""{"asset":{"version":"1.1"}}"""));

        var hydrator = new SceneAssetHydrator(store, NullLogger<SceneAssetHydrator>.Instance);
        var managedScene = new SceneDataset
        {
            DatasetId = Guid.NewGuid(),
            Id = "hydrate-scene",
            Name = "Hydrate",
            AssetRoot = Path.Join(_root, "hydrated"),
            AssetStoragePrefix = "scenes/hydrate/rev1",
        };

        await hydrator.EnsureLocalAsync(managedScene);
        await hydrator.EnsureLocalAsync(managedScene);

        var unmanagedRoot = Path.Join(_root, "unmanaged");
        Directory.CreateDirectory(unmanagedRoot);
        await hydrator.EnsureLocalAsync(managedScene with { DatasetId = Guid.NewGuid(), AssetRoot = unmanagedRoot });

        capture.SumLong("honua_scene_cache_responses_total", ("surface", "hydration"), ("cache_outcome", "miss"))
            .Should().BeGreaterThanOrEqualTo(1);
        capture.SumLong("honua_scene_cache_responses_total", ("surface", "hydration"), ("cache_outcome", "hit"))
            .Should().BeGreaterThanOrEqualTo(1);
        capture.SumLong("honua_scene_cache_responses_total", ("surface", "hydration"), ("cache_outcome", "bypass"))
            .Should().BeGreaterThanOrEqualTo(1);
        capture.SumLong("honua_scene_origin_bytes_total", ("origin", "object_store"), ("operation", "hydrate"), ("outcome", "ok"))
            .Should().BeGreaterThanOrEqualTo(38);
    }

    [UnitTest]
    public async Task SceneJobLease_TracksHighWaterPeakScratchAndValidationAndTilingCpu()
    {
        using var capture = new SceneMetricCapture();
        var budget = SceneJobTestSupport.CreateBudget();

        await budget.RunAsync(
            new SceneJobSource(SceneSourceKind.Model, Bytes: 128),
            (lease, _) =>
            {
                lease.MeasureValidation(() => true);
                lease.MeasureTiling(() => 42);
                lease.ObserveScratchBytes(4096);
                lease.ObserveScratchBytes(1024);
                return Task.FromResult(true);
            },
            CancellationToken.None);

        capture.Snapshot()
            .Should().Contain(obs => obs.Instrument == "honua_scene_job_peak_scratch_bytes" && obs.Value.LongValue == 4096);
        capture.Snapshot()
            .Should().Contain(obs => obs.Instrument == "honua_scene_tiling_cpu_ms" && obs.Value.DoubleValue >= 0);
        capture.SumLong("honua_scene_validation_total", ("source_kind", "model"), ("outcome", "valid"))
            .Should().BeGreaterThanOrEqualTo(1);
    }

    private async Task ExerciseJobPipelineAsync()
    {
        var store = new PinnedSceneObjectStore();
        var registration = new StubRegistrationService();
        var options = Options.Create(new SceneGenerationServerOptions { OutputRoot = Path.Join(_root, "out") });
        var executor = CreateModelExecutor(options, SceneJobTestSupport.CreateBudget(), (registration, store));

        await executor.IngestAsync(
            new ModelSceneIngestRequest(
                Encoding.UTF8.GetBytes(SampleObj),
                $"{SentinelToken}.obj",
                new ModelPlacement(-157.8581, 21.3069),
                SceneId: SentinelSceneId,
                DisplayName: SentinelSignedUrl,
                CreatedBy: SentinelTenant),
            CancellationToken.None);

        var invalidAct = () => executor.IngestAsync(
            new ModelSceneIngestRequest(
                Encoding.UTF8.GetBytes(SampleObj),
                $"{SentinelToken}.obj",
                new ModelPlacement(-157.8581, 999.0),
                SceneId: SentinelSceneId,
                CreatedBy: SentinelTenant),
            CancellationToken.None);
        await invalidAct.Should().ThrowAsync<ValidationException>();

        var limitedExecutor = CreateModelExecutor(
            options,
            SceneJobTestSupport.CreateBudget(new SceneBudgetOptions { MaxOutputBytes = 8 }),
            (registration, store));
        var limitedAct = () => limitedExecutor.IngestAsync(
            new ModelSceneIngestRequest(
                Encoding.UTF8.GetBytes(SampleObj),
                "small.obj",
                new ModelPlacement(-157.8581, 21.3069),
                SceneId: "limited-scene"),
            CancellationToken.None);
        await limitedAct.Should().ThrowAsync<SceneLimitExceededException>();
    }

    private ModelScenePublishExecutor CreateModelExecutor(
        IOptions<SceneGenerationServerOptions> options,
        SceneJobBudget budget,
        (StubRegistrationService Registration, PinnedSceneObjectStore Store) deps)
        => new(
            new TestHostEnvironment(_root),
            options,
            NullLogger<ModelScenePublishExecutor>.Instance,
            budget,
            deps.Registration,
            deps.Store);

    private async Task ExerciseOriginAndHydrationAsync()
    {
        var store = new PinnedSceneObjectStore();
        var prefix = $"scenes/{SentinelSceneId}/{SentinelToken}";
        store.Put($"{prefix}/.honua-manifest", Encoding.UTF8.GetBytes("tiles/tile.glb\n"));
        store.Put($"{prefix}/tiles/tile.glb", Encoding.UTF8.GetBytes("glb-bytes-payload"));

        var reader = new SceneObjectOriginReader(
            Options.Create(new SceneObjectOriginOptions()),
            NullLogger<SceneObjectOriginReader>.Instance,
            store,
            [store],
            Options.Create(new CloudStorageOptions { AwsS3 = new AwsS3Options { BucketName = PinnedSceneObjectStore.Bucket } }));
        var scene = new SceneDataset
        {
            DatasetId = Guid.NewGuid(),
            Id = SentinelSceneId,
            Name = SentinelSignedUrl,
            AssetRoot = Path.Join(_root, SentinelSceneId),
            AssetStoragePrefix = prefix,
        };

        var metadata = await reader.GetMetadataAsync(scene, "tiles/tile.glb");
        metadata.Should().NotBeNull();
        await using (var read = await reader.OpenReadAsync(scene, metadata!, new SceneByteRange(0, 8)))
        {
            using var sink = new MemoryStream();
            await read.Content!.CopyToAsync(sink);
        }

        _ = await reader.GetMetadataAsync(scene, $"../{SentinelToken}/secret");

        var hydrator = new SceneAssetHydrator(store, NullLogger<SceneAssetHydrator>.Instance);
        await hydrator.EnsureLocalAsync(scene);
        await hydrator.EnsureLocalAsync(scene);
    }

    private static void ExerciseDeliveryMetrics()
    {
        SceneDeliveryMetrics.RecordEgressBytes(SceneDeliverySurface.Tileset, SceneAccessTier.Public, 512);
        SceneDeliveryMetrics.RecordEgressBytes(SceneDeliverySurface.Asset, SceneAccessTier.Protected, 1024);
        SceneDeliveryMetrics.RecordCacheResponse(SceneCacheSurface.Tileset, SceneCacheOutcome.NotModified);
        SceneDeliveryMetrics.RecordCacheResponse(SceneCacheSurface.Asset, SceneCacheOutcome.Bypass);
    }

    private static Task SampleStoredUsageAsync()
    {
        var ledger = new RecordingSceneJobLedger
        {
            Usage = new SceneUsage
            {
                Active = new SceneUsageTotal(2, 4096),
                Superseded = new SceneUsageTotal(1, 512),
                Abandoned = new SceneUsageTotal(1, 256),
                InFlightSources = new SceneUsageTotal(1, 1024),
                InFlightOutputBytes = 2048,
            },
        };
        var sampler = new SceneUsageSampler(ledger, TimeProvider.System, NullLogger<SceneUsageSampler>.Instance);
        return sampler.SampleAsync(CancellationToken.None);
    }
}
