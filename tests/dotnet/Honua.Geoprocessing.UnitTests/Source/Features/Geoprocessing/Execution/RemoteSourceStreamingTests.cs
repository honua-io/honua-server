// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Geometries;
using Honua.FileStorage;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class RemoteSourceStreamingTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "honua-remote-stream-" + Guid.NewGuid().ToString("N"));
    private readonly string _scratchRoot;
    private readonly GeoprocessingOutputStagingOptions _staging;
    private readonly Dictionary<string, ExecutionJobRecord> _records = new(StringComparer.Ordinal);
    private readonly IExecutionJobStore _jobs = Substitute.For<IExecutionJobStore>();

    public RemoteSourceStreamingTests()
    {
        Directory.CreateDirectory(_root);
        _scratchRoot = Path.Join(_root, "worker-scratch");
        var shared = Path.Join(_root, "shared-store");
        Directory.CreateDirectory(shared);
        _staging = GeoprocessingOutputStoreTestHelper.Attest(new GeoprocessingOutputStagingOptions
        {
            Enabled = true,
            LocalRootPath = shared,
            StoreReference = "remote-stream-store",
            MaxInlineArtifactBytes = 2048,
        });
        _jobs.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(_records.GetValueOrDefault(call.ArgAt<string>(0))));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [UnitTheory]
    [InlineData("source.ogc-features")]
    [InlineData("source.wfs")]
    [InlineData("source.honua-layer")]
    [InlineData("source.postgis")]
    public async Task RemoteSource_LargeStreamWithStagingEnabled_SpillsToDurableStreamWithoutFullBuffering(string processId)
    {
        var payload = new string('p', 600);
        var features = Enumerable.Range(0, 12).Select(i => new DagSourceFeature
        {
            GeometryGeoJson = $$"""{"type":"Point","coordinates":[{{10 + i}},{{20 + i}},{{3.5 + i}}]}""",
            Srid = 4326,
            Attributes = new Dictionary<string, object?> { ["seq"] = i, ["blob"] = payload },
        }).ToArray();

        var store = new FileSystemGeoprocessingOutputObjectStore(Options.Create(_staging));
        var quota = new WorkerScratchDiskQuota();
        var (result, artifactRef) = await DispatchAsync(new DispatchArgs
        {
            ProcessId = processId,
            Source = new StreamingTestSource(processId, features),
            Store = store,
            Quota = quota,
        });

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        await AssertSpilledRemoteStreamAsync(artifactRef, store, quota);
    }

    private async Task AssertSpilledRemoteStreamAsync(
        string? artifactRef,
        FileSystemGeoprocessingOutputObjectStore store,
        WorkerScratchDiskQuota quota)
    {
        DurableFeatureStream.TryParse(artifactRef, out var descriptor).Should().BeTrue();
        descriptor!.Count.Should().Be(12);
        descriptor.Bytes.Should().BeGreaterThan(_staging.MaxInlineArtifactBytes);
        descriptor.CrsState.Should().Be("known");
        descriptor.Srid.Should().Be(4326);
        descriptor.HasZ.Should().BeTrue();
        descriptor.HasM.Should().BeFalse();
        descriptor.SchemaDigest.Should().NotBeNullOrEmpty().And.HaveLength(64);
        quota.ActiveWorkerBytes.Should().Be(0, "scratch reservation must be released after staging");
        if (Directory.Exists(_scratchRoot))
        {
            Directory.EnumerateFiles(_scratchRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }

        var readBack = new List<IFeature>();
        await foreach (var feature in DurableFeatureStream.ReadAsync(artifactRef!, _records["remote-job"], _jobs, store, _staging))
        {
            readBack.Add(feature);
        }

        readBack.Should().HaveCount(12);
        readBack[0].Geometry.Coordinate.Z.Should().Be(3.5);
        readBack[11].Attributes.GetOptionalValue("seq").Should().Be(11L);
    }

    [UnitTest]
    public async Task RemoteSource_PostgisEwkbWithMAndZ_Preserves4DCoordinatesThroughDurableStream()
    {
        var features = BuildPostgisEwkbFeatures(count: 8);
        var source = new StreamingTestSource("source.postgis", features);
        var store = new FileSystemGeoprocessingOutputObjectStore(Options.Create(_staging));
        var (result, artifactRef) = await DispatchAsync(new DispatchArgs
        {
            ProcessId = "source.postgis",
            Source = source,
            Store = store,
            Quota = new WorkerScratchDiskQuota(),
        });

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        DurableFeatureStream.TryParse(artifactRef, out var descriptor).Should().BeTrue();
        descriptor!.Srid.Should().Be(32633);
        descriptor.HasZ.Should().BeTrue();
        descriptor.HasM.Should().BeTrue();

        var restored = new List<IFeature>();
        await foreach (var f in DurableFeatureStream.ReadAsync(artifactRef!, _records["remote-job"], _jobs, store, _staging))
        {
            restored.Add(f);
        }

        restored.Should().HaveCount(8);
        var coord = restored[0].Geometry.Coordinate;
        restored[0].Geometry.SRID.Should().Be(32633);
        coord.X.Should().Be(500123.5);
        coord.Y.Should().Be(4649776.25);
        coord.Z.Should().Be(142.75);
        coord.M.Should().Be(88.125);
    }

    private static DagSourceFeature[] BuildPostgisEwkbFeatures(int count)
    {
        var factory = new GeometryFactory(new PrecisionModel(), 32633);
        var pointZm = factory.CreatePoint(new CoordinateZM(500123.5, 4649776.25, 142.75, 88.125));
        var ewkb = new GeometryWkbWriter { EmbedsSrid = true, WritesZ = true, WritesM = true }.Write(pointZm);
        return Enumerable.Range(0, count).Select(i => new DagSourceFeature
        {
            GeometryGeoJson = """{"type":"Point","coordinates":[500123.5,4649776.25,142.75]}""",
            GeometryEwkb = ewkb,
            Srid = 32633,
            Attributes = new Dictionary<string, object?> { ["seq"] = i, ["pad"] = new string('z', 500) },
        }).ToArray();
    }

    [UnitTest]
    public async Task RemoteSource_StagingDisabledAboveInlineCeiling_FailsNonRetryablyNamingSetting()
    {
        var disabledStaging = new GeoprocessingOutputStagingOptions
        {
            Enabled = false,
            MaxInlineArtifactBytes = 2048,
        };
        var features = Enumerable.Range(0, 10).Select(i => new DagSourceFeature
        {
            GeometryGeoJson = """{"type":"Point","coordinates":[1,2]}""",
            Srid = 4326,
            Attributes = new Dictionary<string, object?> { ["blob"] = new string('a', 512), ["i"] = i },
        }).ToArray();

        var source = new StreamingTestSource("source.ogc-features", features);
        var (result, artifactRef) = await DispatchAsync(new DispatchArgs
        {
            ProcessId = "source.ogc-features",
            Source = source,
            Quota = new WorkerScratchDiskQuota(),
            StagingOverride = disabledStaging,
        });

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Geoprocessing__OutputStaging__Enabled");
        artifactRef.Should().BeNull();
    }

    [UnitTest]
    public async Task RemoteSource_InterruptedMidStream_CleansUpScratchFilesAndReleasesQuota()
    {
        var source = new InterruptingSource("source.ogc-features", triggerAt: 6);
        var store = new FileSystemGeoprocessingOutputObjectStore(Options.Create(_staging));
        var quota = new WorkerScratchDiskQuota();
        using var cts = new CancellationTokenSource();

        var act = () => DispatchAsync(new DispatchArgs
        {
            ProcessId = "source.ogc-features",
            Source = source,
            Store = store,
            Quota = quota,
            CancellationToken = cts.Token,
            OnFeature = () => { if (source.Emitted >= 6) { cts.Cancel(); } },
        });

        await FluentActions.Awaiting(act).Should().ThrowAsync<OperationCanceledException>();
        quota.ActiveWorkerBytes.Should().Be(0);
        if (Directory.Exists(_scratchRoot))
        {
            Directory.EnumerateFiles(_scratchRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
    }

    [UnitTest]
    public async Task RemoteSource_SmallFeatureServerOutput_StaysInlineWithSridMember()
    {
        var processId = RemoteSourceExecutor.FeatureServiceSourceId;
        var source = new StreamingTestSource(processId,
        [
            new DagSourceFeature
            {
                GeometryGeoJson = """{"type":"Point","coordinates":[1,2]}""",
                Srid = 3857,
                Attributes = new Dictionary<string, object?> { ["name"] = "tiny" },
            }
        ]);
        var store = new FileSystemGeoprocessingOutputObjectStore(Options.Create(_staging));
        var (result, artifactRef) = await DispatchAsync(new DispatchArgs
        {
            ProcessId = processId,
            Source = source,
            Store = store,
            Quota = new WorkerScratchDiskQuota(),
            ExtraInputs = [("outSrid", "3857")],
        });

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        artifactRef.Should().StartWith(FeatureCollectionArtifact.DataUriPrefix);
        using var doc = JsonDocument.Parse(Convert.FromBase64String(artifactRef![FeatureCollectionArtifact.DataUriPrefix.Length..]));
        doc.RootElement.GetProperty("srid").GetInt32().Should().Be(3857);
    }

    private sealed record DispatchArgs
    {
        public required string ProcessId { get; init; }
        public required IDagFeatureSource Source { get; init; }
        public IGeoprocessingOutputObjectStore? Store { get; init; }
        public required WorkerScratchDiskQuota Quota { get; init; }
        public GeoprocessingOutputStagingOptions? StagingOverride { get; init; }
        public (string Name, string Value)[]? ExtraInputs { get; init; }
        public Action? OnFeature { get; init; }
        public CancellationToken CancellationToken { get; init; }
    }

    private async Task<(JobExecutionResult Result, string? ArtifactRef)> DispatchAsync(DispatchArgs args)
    {
        await using var provider = BuildServiceProvider(args);
        var dispatcher = BuildRemoteDispatcher(provider, args);
        var inputs = BuildInputs(args.ProcessId, args.ExtraInputs);
        var job = GeoprocessingJobTestHelper.CreateStepJob(
            "remote-job", args.ProcessId, inputs.Select(kv => (kv.Key, kv.Value)).ToArray());
        _records[job.OperationId] = job;

        string? published = null;
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns(job.OperationId);
        context.When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                published = call.ArgAt<string>(0);
                _records[job.OperationId] = job with { ArtifactReferences = [published] };
            });

        if (args.Source is InterruptingSource interrupting)
        {
            interrupting.OnYield = args.OnFeature;
        }

        var result = await dispatcher.ExecuteAsync(job, context, args.CancellationToken);
        _records[job.OperationId] = _records[job.OperationId] with { Status = result.Status };
        return (result, published);
    }

    private static ServiceProvider BuildServiceProvider(DispatchArgs args)
    {
        var services = new ServiceCollection();
        services.AddSingleton(args.Source);
        if (args.ProcessId == "source.postgis")
        {
            var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
            resolver.ResolveConnectionStringAsync("ext", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult("Host=ext;Database=ext"));
            services.AddSingleton(resolver);
        }

        return services.BuildServiceProvider();
    }

    private GeoprocessingDispatchJobExecutor BuildRemoteDispatcher(ServiceProvider provider, DispatchArgs args)
    {
        var execMonitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        execMonitor.CurrentValue.Returns(new GeoprocessingExecutorOptions
        {
            OutputRootDirectory = _scratchRoot,
            MaxStreamBufferFeatures = 4,
        });
        var stagingMonitor = Substitute.For<IOptionsMonitor<GeoprocessingOutputStagingOptions>>();
        stagingMonitor.CurrentValue.Returns(args.StagingOverride ?? _staging);

        var executor = RemoteSourceExecutor.ForProcess(
            args.ProcessId, provider.GetRequiredService<IServiceScopeFactory>(), execMonitor, NullLogger<RemoteSourceExecutor>.Instance);
        return new GeoprocessingDispatchJobExecutor(
            [executor],
            NullLogger<GeoprocessingDispatchJobExecutor>.Instance,
            new GeoprocessingDispatchDependencies
            {
                OutputStore = args.Store,
                JobStore = _jobs,
                StagingOptions = stagingMonitor,
                ExecutorOptions = execMonitor,
                ScratchQuota = args.Quota,
            });
    }

    private static Dictionary<string, string> BuildInputs(string processId, (string Name, string Value)[]? extra)
    {
        var dict = processId switch
        {
            "source.ogc-features" => new Dictionary<string, string> { ["serviceUrl"] = "https://example.com/ogc", ["collectionId"] = "c" },
            "source.wfs" => new Dictionary<string, string> { ["serviceUrl"] = "https://example.com/wfs", ["typeName"] = "t" },
            "source.honua-layer" => new Dictionary<string, string> { ["layerId"] = "1" },
            "source.postgis" => new Dictionary<string, string> { ["connectionName"] = "ext", ["table"] = "pts" },
            _ => new Dictionary<string, string> { ["serviceUrl"] = "https://example.com/FeatureServer", [RemoteSourceExecutor.FeatureServiceLayerInput] = "0" },
        };
        if (extra is not null)
        {
            foreach (var (name, value) in extra)
            {
                dict[name] = value;
            }
        }

        return dict;
    }
}
