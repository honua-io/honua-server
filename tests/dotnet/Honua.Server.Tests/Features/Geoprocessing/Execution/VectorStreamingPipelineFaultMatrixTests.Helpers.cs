// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.FileStorage;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class VectorStreamingPipelineFaultMatrixTests
{
    [UnitTest]
    public async Task FileSystemOutputStore_MonotonicReadLease_ShorterConcurrentLeaseDoesNotTruncateLongerLease()
    {
        var store = NewStore();
        var key = GeoprocessingOutputObjectKeys.Build(_staging.KeyPrefix, "lease-job", 1, "features", "s.ndjson");
        await using var data = new MemoryStream(Encoding.UTF8.GetBytes("{}\n"));
        await store.WriteAsync(key, data, "application/x-ndjson");

        (await store.TryAcquireReadLeaseAsync(key, TimeSpan.FromMinutes(30))).Should().BeTrue();
        var leasePath = Path.Join(_staging.LocalRootPath!, key + FileSystemGeoprocessingOutputObjectStore.ReadLeaseSuffix);
        var longTicks = long.Parse(await File.ReadAllTextAsync(leasePath), CultureInfo.InvariantCulture);

        (await store.TryAcquireReadLeaseAsync(key, TimeSpan.FromSeconds(1))).Should().BeTrue();
        var afterShortTicks = long.Parse(await File.ReadAllTextAsync(leasePath), CultureInfo.InvariantCulture);

        afterShortTicks.Should().Be(longTicks, "a shorter concurrent read lease must never shorten an active longer lease");
    }

    [UnitTest]
    public async Task DurableFeatureStream_LongRunningConsumer_RenewsReadLeaseDuringEnumeration()
    {
        var shortLeaseStaging = GeoprocessingOutputStoreTestHelper.Attest(new GeoprocessingOutputStagingOptions
        {
            Enabled = true,
            LocalRootPath = _staging.LocalRootPath,
            StoreReference = _staging.StoreReference,
            MaxInlineArtifactBytes = 1024,
            ReadLeaseDuration = TimeSpan.FromMilliseconds(120),
        });
        var leaseAcquireCount = 0;
        var countingStore = CreateLeaseCountingStore(
            new FileSystemGeoprocessingOutputObjectStore(Options.Create(shortLeaseStaging)),
            () => Interlocked.Increment(ref leaseAcquireCount));
        var (prodJob, artifactRef) = await PublishShortLeaseStreamAsync(countingStore, shortLeaseStaging);

        var seen = 0;
        await foreach (var _ in DurableFeatureStream.ReadAsync(artifactRef, prodJob, _jobs, countingStore, shortLeaseStaging))
        {
            seen++;
            if (seen == 2)
            {
                await Task.Delay(90);
            }
        }

        seen.Should().Be(6);
        Volatile.Read(ref leaseAcquireCount).Should().BeGreaterThanOrEqualTo(2, "consumer must renew read lease while streaming");
    }

    private async Task<(ExecutionJobRecord Job, string ArtifactRef)> PublishShortLeaseStreamAsync(
        IGeoprocessingOutputObjectStore store,
        GeoprocessingOutputStagingOptions staging)
    {
        var prodJob = GeoprocessingJobTestHelper.CreateStepJob("renew-prod", "source.geojson");
        _records[prodJob.OperationId] = prodJob;
        var prodCtx = new ManagedFeatureStreamContext(
            Substitute.For<IJobExecutionContext>(),
            prodJob,
            new ManagedFeatureStreamServices { Store = store, Jobs = _jobs, Options = staging });
        var rows = Enumerable.Range(0, 6)
            .Select(i => (IFeature)new Feature(null, new AttributesTable { { "i", i }, { "p", new string('r', 400) } }))
            .ToArray();
        var published = await FeatureStreamPublisher.PublishAsync(
            new FeatureStreamPublishRequest
            {
                Features = FeatureStreamArtifact.ToAsync(rows),
                ProcessId = "source.geojson",
                InputCount = rows.Length,
                OutputRootDirectory = Path.Join(_root, "renew-scratch"),
                OperationId = prodJob.OperationId,
                ExecutionContext = prodCtx,
            },
            CancellationToken.None);
        var completed = prodJob with { Status = ExecutionJobStatus.Succeeded, ArtifactReferences = [published.ArtifactReference] };
        _records[prodJob.OperationId] = completed;
        return (completed, published.ArtifactReference);
    }

    private async Task<string> RunRemoteSourceAsync(string scratchRoot, DagSourceFeature[] features)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDagFeatureSource>(new StaticDagSource("source.ogc-features", features));
        await using var provider = services.BuildServiceProvider();
        var execOpts = Monitor(new GeoprocessingExecutorOptions { OutputRootDirectory = scratchRoot, MaxStreamBufferFeatures = 4 });
        var executor = RemoteSourceExecutor.ForProcess(
            "source.ogc-features", provider.GetRequiredService<IServiceScopeFactory>(), execOpts, NullLogger<RemoteSourceExecutor>.Instance);
        var dispatcher = CreateDispatcher([executor], execOpts);

        var job = GeoprocessingJobTestHelper.CreateStepJob(
            "step-source", "source.ogc-features", ("serviceUrl", "https://example.com/ogc"), ("collectionId", "matrix"));
        return (await ExecuteJobAsync(dispatcher, job, CancellationToken.None)).Single();
    }

    private sealed record TransformRun
    {
        public required string ScratchRoot { get; init; }
        public required string JobId { get; init; }
        public required string ProcessId { get; init; }
        public required (string Name, string Value)[] Inputs { get; init; }
        public CancellationToken Ct { get; init; }
    }

    private sealed record FileSinkRun
    {
        public required string ScratchRoot { get; init; }
        public required string JobId { get; init; }
        public required string InputRef { get; init; }
        public required string RelativePath { get; init; }
    }

    private async Task<string> RunTransformAsync(TransformRun run)
    {
        var execOpts = Monitor(new GeoprocessingExecutorOptions { OutputRootDirectory = run.ScratchRoot });
        IProcessExecutor executor = run.ProcessId switch
        {
            "transform.attribute-filter" => new AttributeFilterTransformExecutor(execOpts),
            "transform.reproject" => new ReprojectTransformExecutor(execOpts),
            "transform.dedup" => new DedupTransformExecutor(execOpts),
            _ => throw new InvalidOperationException(run.ProcessId),
        };
        var dispatcher = CreateDispatcher([executor], execOpts);
        var job = GeoprocessingJobTestHelper.CreateStepJob(run.JobId, run.ProcessId, run.Inputs);
        return (await ExecuteJobAsync(dispatcher, job, run.Ct)).Single();
    }

    private async Task<List<string>> RunFileSinkAsync(FileSinkRun run)
    {
        var execOpts = Monitor(new GeoprocessingExecutorOptions { OutputRootDirectory = run.ScratchRoot });
        var dispatcher = CreateDispatcher([new GeoJsonFileSinkExecutor(execOpts)], execOpts);
        var job = GeoprocessingJobTestHelper.CreateStepJob(
            run.JobId, GeoJsonFileSinkExecutor.HandledProcessId, ("input", run.InputRef), ("path", run.RelativePath));
        return await ExecuteJobAsync(dispatcher, job, CancellationToken.None);
    }

    private GeoprocessingDispatchJobExecutor CreateDispatcher(
        IProcessExecutor[] executors,
        IOptionsMonitor<GeoprocessingExecutorOptions> execOpts)
        => new(
            executors,
            NullLogger<GeoprocessingDispatchJobExecutor>.Instance,
            new GeoprocessingDispatchDependencies
            {
                OutputStore = NewStore(),
                JobStore = _jobs,
                StagingOptions = Monitor(_staging),
                ExecutorOptions = execOpts,
            });

    private async Task<List<string>> ExecuteJobAsync(GeoprocessingDispatchJobExecutor dispatcher, ExecutionJobRecord job, CancellationToken ct)
    {
        _records[job.OperationId] = job;
        var artifacts = new List<string>();
        var ctx = Substitute.For<IJobExecutionContext>();
        ctx.OperationId.Returns(job.OperationId);
        ctx.When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                artifacts.Add(call.ArgAt<string>(0));
                _records[job.OperationId] = _records[job.OperationId] with { ArtifactReferences = [.. artifacts] };
            });
        ctx.When(c => c.RecordCommittedEffectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                artifacts.Add(call.ArgAt<string>(0));
                _records[job.OperationId] = _records[job.OperationId] with { ArtifactReferences = [.. artifacts] };
            });

        var result = await dispatcher.ExecuteAsync(job, ctx, ct);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        _records[job.OperationId] = _records[job.OperationId] with { Status = result.Status };
        return artifacts;
    }

    private FileSystemGeoprocessingOutputObjectStore NewStore() => new(Options.Create(_staging));

    private static IOptionsMonitor<T> Monitor<T>(T value) where T : class
    {
        var monitor = Substitute.For<IOptionsMonitor<T>>();
        monitor.CurrentValue.Returns(value);
        return monitor;
    }

    private sealed class StaticDagSource(string sourceId, DagSourceFeature[] features) : IDagFeatureSource
    {
        public string SourceId { get; } = sourceId;

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var f in features)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return f;
                await Task.Yield();
            }
        }
    }

    private static IGeoprocessingOutputObjectStore CreateLeaseCountingStore(
        FileSystemGeoprocessingOutputObjectStore inner,
        Action onLease)
    {
        var proxy = Substitute.For<IGeoprocessingOutputObjectStore>();
        proxy.Provider.Returns(_ => inner.Provider);
        proxy.StoreReference.Returns(_ => inner.StoreReference);
        proxy.WriteAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.WriteAsync(call.ArgAt<string>(0), call.ArgAt<Stream>(1), call.ArgAt<string>(2), call.ArgAt<CancellationToken>(3)));
        proxy.OpenReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.OpenReadAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.GetInfoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.GetInfoAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.ListAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.ListAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.DeleteAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.HasActiveReadLeaseAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.HasActiveReadLeaseAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.SetRetentionHoldAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.SetRetentionHoldAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.ReleaseRetentionHoldAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.ReleaseRetentionHoldAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.HasRetentionHoldAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.HasRetentionHoldAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        proxy.TryAcquireReadLeaseAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onLease();
                return inner.TryAcquireReadLeaseAsync(call.ArgAt<string>(0), call.ArgAt<TimeSpan>(1), call.ArgAt<CancellationToken>(2));
            });
        return proxy;
    }
}
