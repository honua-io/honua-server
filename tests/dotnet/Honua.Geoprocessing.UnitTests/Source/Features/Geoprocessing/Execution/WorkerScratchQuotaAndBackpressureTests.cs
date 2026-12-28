// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.FileStorage;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class WorkerScratchQuotaAndBackpressureTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "honua-quota-" + Guid.NewGuid().ToString("N"));
    private readonly string _scratchRoot;
    private readonly GeoprocessingOutputStagingOptions _staging;
    private readonly IExecutionJobStore _jobs = Substitute.For<IExecutionJobStore>();

    public WorkerScratchQuotaAndBackpressureTests()
    {
        Directory.CreateDirectory(_root);
        _scratchRoot = Path.Join(_root, "scratch");
        var shared = Path.Join(_root, "shared");
        Directory.CreateDirectory(shared);
        _staging = GeoprocessingOutputStoreTestHelper.Attest(new GeoprocessingOutputStagingOptions
        {
            Enabled = true,
            LocalRootPath = shared,
            StoreReference = "quota-store",
            MaxInlineArtifactBytes = 1024,
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [UnitTest]
    public void ScratchDiskQuota_EnforcesPerJobAndPerWorkerBounds_AndReleasesAtomically()
    {
        var quota = new WorkerScratchDiskQuota();
        var limits = new GeoprocessingStreamingLimits
        {
            MaxScratchDiskBytesPerWorker = 1000,
            MaxScratchDiskBytesPerJob = 600,
        };

        var job1 = quota.ForJob("job-1", limits);
        var job2 = quota.ForJob("job-2", limits);

        using (var res1 = job1.BeginReservation())
        {
            res1.Reserve(500);
            quota.ActiveWorkerBytes.Should().Be(500);
            quota.ActiveJobBytes("job-1").Should().Be(500);

            var overJob = () => res1.Reserve(150);
            overJob.Should().Throw<ScratchDiskQuotaExceededException>()
                .Which.IsWorkerContention.Should().BeFalse("per-job cap breach is non-retryable");
            quota.ActiveJobBytes("job-1").Should().Be(500);

            using var res2 = job2.BeginReservation();
            res2.Reserve(400);
            quota.ActiveWorkerBytes.Should().Be(900);

            var overWorker = () => res2.Reserve(150);
            overWorker.Should().Throw<ScratchDiskQuotaExceededException>()
                .Which.IsWorkerContention.Should().BeTrue("concurrent worker disk contention is retryable");
            quota.ActiveJobBytes("job-2").Should().Be(400);
            quota.ActiveWorkerBytes.Should().Be(900);
        }

        quota.ActiveWorkerBytes.Should().Be(0);
        quota.ActiveJobBytes("job-1").Should().Be(0);
        quota.ActiveJobBytes("job-2").Should().Be(0);
    }

    [UnitTest]
    public async Task FeatureStreamPublisher_ExceedsJobScratchQuota_FailsAndDeletesSpillFiles()
    {
        var quota = new WorkerScratchDiskQuota();
        var job = CreateJob("quota-job");
        var ctx = CreateScratchQuotaContext(quota, job);
        var features = Enumerable.Range(0, 8)
            .Select(i => (IFeature)new Feature(null, new AttributesTable { { "i", i }, { "blob", new string('q', 600) } }))
            .ToArray();

        await FluentActions.Awaiting(() => FeatureStreamPublisher.PublishAsync(
            new FeatureStreamPublishRequest
            {
                Features = FeatureStreamArtifact.ToAsync(features),
                ProcessId = "source.geojson",
                InputCount = features.Length,
                OutputRootDirectory = _scratchRoot,
                OperationId = job.OperationId,
                ExecutionContext = ctx,
            },
            CancellationToken.None))
            .Should().ThrowAsync<ScratchDiskQuotaExceededException>();

        quota.ActiveWorkerBytes.Should().Be(0);
        quota.ActiveJobBytes(job.OperationId).Should().Be(0);
        if (Directory.Exists(_scratchRoot))
        {
            Directory.EnumerateFiles(_scratchRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
    }

    private ManagedFeatureStreamContext CreateScratchQuotaContext(WorkerScratchDiskQuota quota, ExecutionJobRecord job)
    {
        var limits = new GeoprocessingStreamingLimits
        {
            MaxScratchDiskBytesPerWorker = 16 * 1024,
            MaxScratchDiskBytesPerJob = 2048,
        };
        return new ManagedFeatureStreamContext(
            Substitute.For<IJobExecutionContext>(),
            job,
            new ManagedFeatureStreamServices
            {
                Store = new FileSystemGeoprocessingOutputObjectStore(Options.Create(_staging)),
                Jobs = _jobs,
                Options = _staging,
                ScratchBudget = quota.ForJob(job.OperationId, limits),
                StreamingLimits = limits,
            });
    }

    [UnitTest]
    public async Task BoundedFeatureChannel_AppliesBackpressureAndCancelsProducerOnEarlyConsumerExit()
    {
        const int capacity = 3;
        var producer = new TrackedProducer(total: 100);

        var consumed = 0;
        await foreach (var _ in BoundedFeatureChannel.PipeAsync(producer.ReadAsync(), capacity))
        {
            consumed++;
            if (consumed == 2)
            {
                // Bounded channel holds at most capacity items plus at most one in-flight write.
                producer.Produced.Should().BeLessThanOrEqualTo(consumed + capacity + 2);
                break;
            }
        }

        await producer.Cancelled.WaitAsync(TimeSpan.FromSeconds(5));
        producer.Produced.Should().BeLessThan(20, "producer must stop when consumer aborts");
    }

    private sealed class TrackedProducer(int total)
    {
        private int _produced;
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Produced => Volatile.Read(ref _produced);
        public Task Cancelled => _cancelled.Task;

        public async IAsyncEnumerable<IFeature> ReadAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                for (var i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref _produced);
                    yield return new Feature(null, new AttributesTable { { "i", i } });
                    await Task.Yield();
                }
            }
            finally
            {
                if (ct.IsCancellationRequested)
                {
                    _cancelled.TrySetResult();
                }
            }
        }
    }

    [UnitTest]
    public async Task BoundedFeatureChannel_PropagatesProducerExceptionFidelity()
    {
        static async IAsyncEnumerable<IFeature> FailingSource([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new Feature(null, new AttributesTable { { "i", 0 } });
            await Task.Yield();
            throw new DagSourceIncompleteReadException("upstream truncated");
        }

        var seen = 0;
        var act = async () =>
        {
            await foreach (var _ in BoundedFeatureChannel.PipeAsync(FailingSource(), capacity: 2))
            {
                seen++;
            }
        };

        await act.Should().ThrowAsync<DagSourceIncompleteReadException>().WithMessage("*upstream truncated*");
        seen.Should().Be(1);
    }

    [UnitTest]
    public void GeoprocessingExecutorOptionsValidator_RejectsOutOfRangeStreamingQuotas()
    {
        var validator = new GeoprocessingExecutorOptionsValidator();

        validator.Validate(null, new GeoprocessingExecutorOptions()).Succeeded.Should().BeTrue();
        validator.Validate(null, new GeoprocessingExecutorOptions { MaxScratchDiskBytesPerWorker = 1024 }).Failed.Should().BeTrue();
        validator.Validate(null, new GeoprocessingExecutorOptions { MaxStreamBufferFeatures = 0 }).Failed.Should().BeTrue();
        validator.Validate(null, new GeoprocessingExecutorOptions { MaxStreamBytes = DurableFeatureStream.MaximumBytes + 1 }).Failed.Should().BeTrue();
        validator.Validate(null, new GeoprocessingExecutorOptions { MaxBoundedMaterializationFeatures = 0 }).Failed.Should().BeTrue();
    }

    private static ExecutionJobRecord CreateJob(string id) => new()
    {
        OperationId = id,
        AttemptCount = 1,
        Status = ExecutionJobStatus.Running,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Audit = new OperationAuditInfo
        {
            RequestedBy = "alice",
            SubmitterSecurityContext = new JobSecurityContext("alice", "tenant-a", []) { OwnerActorId = "alice" },
        },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            WorkloadName = "source.geojson",
            Parameters = new Dictionary<string, string>(),
        },
    };
}
