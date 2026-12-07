// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ControlPlane;
using Honua.TestKit.Helpers;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    [UnitTest]
    public void BuildClaimLoopKinds_WithoutOptions_RunsOneLoopForEveryKind()
    {
        var store = new InMemoryExecutionJobStore();
        using var service = CreateClaimLoopService(new KindAwareJobQueue(store), [
            new SignallingExecutor(ExecutionJobKind.FileImport),
            new SignallingExecutor(ExecutionJobKind.LayerPublish),
        ]);

        var loop = Assert.Single(service.BuildClaimLoopKinds());
        Assert.Equal([ExecutionJobKind.FileImport, ExecutionJobKind.LayerPublish], loop.Order());
    }

    [UnitTest]
    public void BuildClaimLoopKinds_WithRoomForThree_KeepsTheLastLoopForShortKinds()
    {
        var store = new InMemoryExecutionJobStore();
        using var service = CreateClaimLoopService(new KindAwareJobQueue(store), [
            new SignallingExecutor(ExecutionJobKind.FileImport),
            new SignallingExecutor(ExecutionJobKind.LayerPublish),
            new SignallingExecutor(ExecutionJobKind.Export),
        ]);
        service.MaxConcurrentJobs = 3;

        var loops = service.BuildClaimLoopKinds();

        Assert.Equal(3, loops.Count);
        Assert.All(loops.Take(2), loop => Assert.Contains(ExecutionJobKind.FileImport, loop));
        Assert.Equal([ExecutionJobKind.LayerPublish, ExecutionJobKind.Export], loops[2].Order());
    }

    [UnitTest]
    public void BuildClaimLoopKinds_WorkerWithoutShortKinds_KeepsEveryLoopGeneral()
    {
        var store = new InMemoryExecutionJobStore();
        using var service = CreateClaimLoopService(new KindAwareJobQueue(store), [
            new SignallingExecutor(ExecutionJobKind.Geoprocessing),
        ]);
        service.MaxConcurrentJobs = 2;

        Assert.All(service.BuildClaimLoopKinds(), loop => Assert.Equal([ExecutionJobKind.Geoprocessing], loop));
    }

    [UnitTest]
    public async Task ExecuteAsync_LayerPublishRunsWhileLongImportsHoldTheGeneralLoop()
    {
        var store = new InMemoryExecutionJobStore();
        var queue = new KindAwareJobQueue(store);
        await queue.AddQueuedAsync("import-1", ExecutionJobKind.FileImport);
        await queue.AddQueuedAsync("import-2", ExecutionJobKind.FileImport);
        await queue.AddQueuedAsync("publish-1", ExecutionJobKind.LayerPublish);

        var importRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var import = new SignallingExecutor(ExecutionJobKind.FileImport, importRelease.Task);
        var publish = new SignallingExecutor(ExecutionJobKind.LayerPublish);
        using var service = CreateClaimLoopService(queue, [import, publish]);
        service.MaxConcurrentJobs = 2;

        using var stopping = new CancellationTokenSource();
        await service.StartAsync(stopping.Token);
        try
        {
            await import.FirstStarted.WaitAsync(TimeSpan.FromSeconds(10));
            await publish.FirstStarted.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(["import-1"], import.StartedOperations);
            Assert.Equal(ExecutionJobStatus.Running, (await store.GetAsync("import-1"))!.Status);
            Assert.Equal(ExecutionJobStatus.Queued, (await store.GetAsync("import-2"))!.Status);
        }
        finally
        {
            importRelease.TrySetResult();
            await stopping.CancelAsync();
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTheory]
    [InlineData(2, 1, ExecutionJobStatus.Failed)]
    [InlineData(0, 1, ExecutionJobStatus.Queued)]
    [InlineData(2, 0, ExecutionJobStatus.Queued)]
    public async Task StopAsync_ProviderStoppedWorker_FailsAJobOlderThanItsMaxDurationInsteadOfHandingItBack(
        int ageHours, int earlierAttempts, ExecutionJobStatus expected)
    {
        var store = new InMemoryExecutionJobStore();
        var queue = new KindAwareJobQueue(store);
        await queue.AddQueuedAsync("import-1", ExecutionJobKind.FileImport, TimeSpan.FromHours(ageHours));
        var queued = (await store.GetAsync("import-1"))!;
        await store.SetAsync(queued with { AttemptCount = earlierAttempts });
        var import = new SignallingExecutor(ExecutionJobKind.FileImport, new TaskCompletionSource().Task);
        using var service = CreateClaimLoopService(queue, [import]);
        service.RequeueOnShutdown = true;

        await service.StartAsync(CancellationToken.None);
        await import.FirstStarted.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        var job = (await store.GetAsync("import-1"))!;
        Assert.Equal(expected, job.Status);
        if (expected == ExecutionJobStatus.Failed)
        {
            Assert.Contains("maximum duration", job.ErrorMessage, StringComparison.Ordinal);
        }
    }

    private static JobExecutionService CreateClaimLoopService(KindAwareJobQueue queue, IJobExecutor[] executors)
        => new(
            queue.Queue,
            queue.Store,
            executors,
            new ExecutionJobCancellationTokens(),
            Array.Empty<IJobTerminalCallback>(),
            null,
            NullLogger<JobExecutionService>.Instance);

    // Each run waits for the release signal; the single-argument form finishes at once.
    private sealed class SignallingExecutor(ExecutionJobKind kind, Task releaseSignal) : IJobExecutor
    {
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _started = [];

        public SignallingExecutor(ExecutionJobKind kind)
            : this(kind, Task.CompletedTask)
        {
        }

        public ExecutionJobKind Kind => kind;

        public Task FirstStarted => _firstStarted.Task;

        public IReadOnlyList<string> StartedOperations
        {
            get
            {
                lock (_started)
                {
                    return [.. _started];
                }
            }
        }

        public async Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job, IJobExecutionContext context, CancellationToken cancellationToken)
        {
            lock (_started)
            {
                _started.Add(job.OperationId);
            }

            _firstStarted.TrySetResult();
            await releaseSignal.WaitAsync(cancellationToken).ConfigureAwait(false);

            return JobExecutionResult.Succeeded();
        }
    }

    // Claims in arrival order, honouring the loop's accepted kinds the way the Postgres claim does.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1711:Identifiers should not have incorrect suffix",
        Justification = "Test double for IJobQueue.")]
    private sealed class KindAwareJobQueue
    {
        private readonly List<string> _queued = [];
        private readonly Lock _gate = new();

        public KindAwareJobQueue(InMemoryExecutionJobStore store)
        {
            Store = store;
            Queue = Substitute.For<IJobQueue>();
            Queue.EnqueueAsync(Arg.Any<string>(), Arg.Any<OperationPriority>(), Arg.Any<CancellationToken>())
                .Returns(call => EnqueueInternal(call.ArgAt<string>(0)));
            Queue.RequeueAsync(Arg.Any<string>(), Arg.Any<OperationPriority>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
                .Returns(call => EnqueueInternal(call.ArgAt<string>(0)));
            Queue.TryClaimAsync(
                    Arg.Any<string>(),
                    Arg.Any<IReadOnlySet<ExecutionJobKind>?>(),
                    Arg.Any<IReadOnlySet<string>?>(),
                    Arg.Any<CancellationToken>())
                .Returns(call => ClaimInternalAsync(
                    call.ArgAt<string>(0),
                    call.ArgAt<IReadOnlySet<ExecutionJobKind>?>(1),
                    call.ArgAt<CancellationToken>(3)));
            Queue.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => RemoveInternal(call.ArgAt<string>(0)));
            Queue.GetQueueDepthAsync(Arg.Any<CancellationToken>())
                .Returns(_ => GetDepthInternal());
        }

        public InMemoryExecutionJobStore Store { get; }

        public IJobQueue Queue { get; }

        public async Task AddQueuedAsync(string operationId, ExecutionJobKind kind, TimeSpan? age = null)
        {
            var now = DateTimeOffset.UtcNow;
            await Store.TryCreateAsync(new ExecutionJobRecord
            {
                OperationId = operationId,
                Status = ExecutionJobStatus.Queued,
                CreatedAt = now - (age ?? TimeSpan.Zero),
                UpdatedAt = now,
                Spec = new ExecutionJobSpec
                {
                    Kind = kind,
                    TargetKind = BatchComputeTargetKind.KubernetesJob,
                    Backend = "local",
                    WorkloadName = "test",
                },
            });
            await EnqueueInternal(operationId);
        }

        private Task EnqueueInternal(string operationId)
        {
            lock (_gate)
            {
                if (!_queued.Contains(operationId))
                {
                    _queued.Add(operationId);
                }
            }

            return Task.CompletedTask;
        }

        private async Task<string?> ClaimInternalAsync(
            string workerId,
            IReadOnlySet<ExecutionJobKind>? acceptedKinds,
            CancellationToken cancellationToken)
        {
            ExecutionJobRecord? claimed = null;
            lock (_gate)
            {
                foreach (var operationId in _queued)
                {
                    var job = Store.GetAsync(operationId, cancellationToken).GetAwaiter().GetResult();
                    if (job is not null && (acceptedKinds is null || acceptedKinds.Contains(job.Spec.Kind)))
                    {
                        _queued.Remove(operationId);
                        claimed = job with
                        {
                            Status = ExecutionJobStatus.Provisioning,
                            ClaimedBy = workerId,
                            ClaimedAt = DateTimeOffset.UtcNow,
                            LastHeartbeatAt = DateTimeOffset.UtcNow,
                            AttemptCount = job.AttemptCount + 1,
                        };
                        break;
                    }
                }
            }

            if (claimed is null)
            {
                return null;
            }

            await Store.SetAsync(claimed, cancellationToken: cancellationToken);
            return claimed.OperationId;
        }

        private Task RemoveInternal(string operationId)
        {
            lock (_gate)
            {
                _queued.Remove(operationId);
            }

            return Task.CompletedTask;
        }

        private Task<long> GetDepthInternal()
        {
            lock (_gate)
            {
                return Task.FromResult((long)_queued.Count);
            }
        }
    }
}
