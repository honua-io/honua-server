// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Import.FileImport.Durable;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Import;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Import;

public sealed class UniversalImportJobServiceDurableDispatchTests
{
    private const string BatchBackendName = "honua-aws-batch";

    private static ExecutionJobDefinition GpBatchWorkload(string? runtimeProfile = null) => new()
    {
        WorkloadId = "gp-batch",
        TargetKind = BatchComputeTargetKind.AwsBatch,
        Backend = BatchBackendName,
        Kind = ExecutionJobKind.Geoprocessing,
        WorkloadName = "gp-batch",
        ArtifactReference = "honua/server:test",
        RuntimeProfile = runtimeProfile,
        Parameters = new Dictionary<string, string>
        {
            ["batch.job_queue_arn"] = "gp-queue",
            ["batch.job_definition_arn.s"] = "gp-def-s:3",
        },
    };

    private static ImportRequest StagedRequest() => new()
    {
        CloudFileId = "imports/2026/10/large.geojson",
        FileName = "large.geojson",
        SourceKind = "cloud-file",
        SourceUrl = "https://example.test/large.geojson",
        TableName = "large_import",
        TargetSchema = "honua_data",
        SourceSrid = 4326,
        SourceLayer = "layer_b",
        TargetSrid = 3857,
        LoadMode = ImportLoadMode.Replace,
        CorrelationId = "corr-1",
        OperationInstanceId = "opinst-1",
        TenantId = "tenant-a",
    };

    [UnitTest]
    public void Decide_DurableRuntimeWithRemoteWorkload_RoutesToBatchEvenOnLambda()
    {
        var decision = BackgroundImportRunnerDecision.Decide(true, GpBatchWorkload(), frozenBetweenRequests: true);

        decision.Mode.Should().Be(BackgroundImportRunnerMode.DurableRemote);
        decision.Runner.Should().Be(ImportJobRunners.Batch);
        decision.AcceptsBackgroundImports.Should().BeTrue();
        decision.UnavailableReason.Should().BeNull();
    }

    [UnitTest]
    public void Decide_LambdaWithoutRunner_RefusesBackgroundImports()
    {
        foreach (var durable in new[] { false, true })
        {
            var decision = BackgroundImportRunnerDecision.Decide(durable, remoteWorkload: null, frozenBetweenRequests: true);

            decision.Mode.Should().Be(BackgroundImportRunnerMode.Unavailable);
            decision.Runner.Should().Be(ImportJobRunners.Unavailable);
            decision.AcceptsBackgroundImports.Should().BeFalse();
            decision.UnavailableReason.Should().Be(BackgroundImportRunnerDecision.DurableRunnerRequiredReason);
        }
    }

    [UnitTest]
    public void Decide_BatchRunnerWithHostLocalFileStorage_IsNotUsed()
    {
        var lambda = BackgroundImportRunnerDecision.Decide(true, GpBatchWorkload(), frozenBetweenRequests: true, sharedFileStorage: false);
        lambda.Mode.Should().Be(BackgroundImportRunnerMode.Unavailable);
        lambda.UnavailableReason.Should().Be(BackgroundImportRunnerDecision.SharedFileStorageRequiredReason);

        BackgroundImportRunnerDecision.Decide(true, GpBatchWorkload(), frozenBetweenRequests: false, sharedFileStorage: false).Mode
            .Should().Be(BackgroundImportRunnerMode.DurableLocal);
    }

    [UnitTest]
    public void Decide_LongLivedHost_UsesLocalDurableQueueOrInProcessRunner()
    {
        BackgroundImportRunnerDecision.Decide(true, null, frozenBetweenRequests: false).Mode
            .Should().Be(BackgroundImportRunnerMode.DurableLocal);
        BackgroundImportRunnerDecision.Decide(false, null, frozenBetweenRequests: false).Mode
            .Should().Be(BackgroundImportRunnerMode.InProcess);
        BackgroundImportRunnerDecision.Decide(false, GpBatchWorkload(), frozenBetweenRequests: false).Mode
            .Should().Be(BackgroundImportRunnerMode.InProcess, "a workload without the durable substrate cannot be drained");
        BackgroundImportRunnerDecision.Decide(true, null, false).Runner.Should().Be(ImportJobRunners.InProcess);
    }

    [UnitTest]
    public void IsFrozenBetweenRequestsHost_DetectsLambdaApiAndEventHandlers()
    {
        static IConfiguration Config(params (string Key, string Value)[] values)
            => new ConfigurationBuilder()
                .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
                .Build();

        BackgroundImportRunnerDecision.IsFrozenBetweenRequestsHost(Config(("AWS_LAMBDA_FUNCTION_NAME", "honua-api")))
            .Should().BeTrue();
        BackgroundImportRunnerDecision.IsFrozenBetweenRequestsHost(Config(("HONUA_CONTROL_PLANE_LAMBDA_HANDLER", "scheduled-tick")))
            .Should().BeTrue();
        BackgroundImportRunnerDecision.IsFrozenBetweenRequestsHost(Config(("HOSTNAME", "ecs-task")))
            .Should().BeFalse();
    }

    [UnitTest]
    public void SelectRemoteWorkload_TakesOnlyAFileImportWorkloadAndSkipsLocalCustomCodeAndUnregistered()
    {
        var backends = new IBatchComputeBackend[] { new StubBatchComputeBackend(BatchBackendName, BatchComputeTargetKind.AwsBatch) };
        var local = GpBatchWorkload() with { WorkloadId = "local", Backend = LocalBatchComputeBackend.BackendId, TargetKind = BatchComputeTargetKind.KubernetesJob };
        var customCode = GpBatchWorkload("custom-code") with { WorkloadId = "custom" };
        var unregistered = GpBatchWorkload() with { WorkloadId = "azure", Backend = "honua-azure-batch", TargetKind = BatchComputeTargetKind.AzureBatch };
        var gp = GpBatchWorkload();
        var import = GpBatchWorkload() with { WorkloadId = "import-batch", Kind = ExecutionJobKind.FileImport };

        BackgroundImportRunnerDecision.SelectRemoteWorkload([local, customCode, unregistered], backends).Should().BeNull();
        BackgroundImportRunnerDecision.SelectRemoteWorkload([local, gp], backends)
            .Should().BeNull("a geoprocessing workload must not capture background imports");
        BackgroundImportRunnerDecision.SelectRemoteWorkload([gp, import], backends)!.WorkloadId.Should().Be("import-batch");
    }

    [UnitTest]
    public void SelectRemoteWorkload_GeoprocessingBatchWorkloads_KeepImportsAndPublishesOnTheServer()
    {
        var backends = new IBatchComputeBackend[] { new StubBatchComputeBackend(BatchBackendName, BatchComputeTargetKind.AwsBatch) };
        ExecutionJobDefinition[] installerWorkloads =
        [
            GpBatchWorkload(),
            GpBatchWorkload(RuntimeProfiles.Native) with { WorkloadId = "gp-batch-native" },
        ];
        var publish = GpBatchWorkload() with { WorkloadId = "publish-batch", Kind = ExecutionJobKind.LayerPublish };

        BackgroundImportRunnerDecision.SelectRemoteWorkload(installerWorkloads, backends).Should().BeNull();
        LayerPublishRunnerDecision.SelectRemoteWorkload(installerWorkloads, backends).Should().BeNull();
        LayerPublishRunnerDecision.SelectRemoteWorkload([.. installerWorkloads, publish], backends)!
            .WorkloadId.Should().Be("publish-batch");
    }

    [UnitTest]
    public async Task QueueImportAsync_WithBatchRunner_SubmitsFileImportJobCarryingStorageReference()
    {
        var jobStore = new InMemoryExecutionJobStore();
        var progressStore = new AcceptingInMemoryProgressStore();
        var backend = new StubBatchComputeBackend(BatchBackendName, BatchComputeTargetKind.AwsBatch);
        var inProcess = new ProgressReadingImportJobService(progressStore);
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(true, GpBatchWorkload(), frozenBetweenRequests: true),
            inProcess, jobStore, progressStore, [backend]);

        var jobId = await service.QueueImportAsync(StagedRequest(), 85_688_964);

        inProcess.QueuedRequests.Should().BeEmpty("a durable runner never runs the import in the accepting host");
        backend.StartCalls.Should().Be(1);
        var job = await jobStore.GetAsync(jobId);
        job.Should().NotBeNull();
        job!.Spec.Kind.Should().Be(ExecutionJobKind.FileImport);
        job.Spec.Backend.Should().Be(BatchBackendName);
        job.Spec.TargetKind.Should().Be(BatchComputeTargetKind.AwsBatch);
        job.Spec.WorkloadId.Should().Be("gp-batch");
        job.Spec.Artifact.Should().Be("honua/server:test");
        job.AttemptCount.Should().Be(1);
        job.ProviderOperationId.Should().Be("provider-1");
        job.Audit.CorrelationId.Should().Be("corr-1");
        job.Spec.Parameters.Should().Contain(new Dictionary<string, string>
        {
            ["batch.job_queue_arn"] = "gp-queue",
            ["batch.job_definition_arn.s"] = "gp-def-s:3",
            [FileImportJobParameters.CloudFileId] = "imports/2026/10/large.geojson",
            [FileImportJobParameters.TableName] = "large_import",
            [FileImportJobParameters.TargetSchema] = "honua_data",
            [FileImportJobParameters.SourceSrid] = "4326",
            [FileImportJobParameters.TargetSrid] = "3857",
            [FileImportJobParameters.LoadMode] = "Replace",
            [FileImportJobParameters.SourceUrl] = "https://example.test/large.geojson",
            [FileImportJobParameters.FileSizeBytes] = "85688964",
            [FileImportJobParameters.Runner] = ImportJobRunners.Batch,
        });

        var progress = await service.GetProgressAsync(jobId);
        progress!.Status.Should().Be(ImportStatus.Queued);
        progress.Runner.Should().Be(ImportJobRunners.Batch);
        progress.InstanceId.Should().Be("api-instance-1");
        progress.CloudFileId.Should().Be("imports/2026/10/large.geojson");
    }

    [UnitTest]
    public async Task QueueImportAsync_WithLocalDurableRunner_EnqueuesOnTheSharedQueue()
    {
        var jobStore = new InMemoryExecutionJobStore();
        var progressStore = new AcceptingInMemoryProgressStore();
        var queue = Substitute.For<IJobQueue>();
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(true, null, frozenBetweenRequests: false),
            new ProgressReadingImportJobService(progressStore), jobStore, progressStore, [], queue);

        var jobId = await service.QueueImportAsync(StagedRequest(), 1024);

        await queue.Received(1).EnqueueAsync(jobId, Arg.Any<OperationPriority>(), Arg.Any<CancellationToken>());
        var job = await jobStore.GetAsync(jobId);
        job!.Spec.Backend.Should().Be(LocalBatchComputeBackend.BackendId);
        job.Spec.Kind.Should().Be(ExecutionJobKind.FileImport);
        job.Spec.Parameters[FileImportJobParameters.Runner].Should().Be(ImportJobRunners.InProcess);
        (await service.GetProgressAsync(jobId))!.Runner.Should().Be(ImportJobRunners.InProcess);
    }

    [UnitTest]
    public async Task QueueImportAsync_WithoutDurableRunnerOnLongLivedHost_UsesInProcessRunner()
    {
        var progressStore = new AcceptingInMemoryProgressStore();
        var inProcess = new ProgressReadingImportJobService(progressStore);
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(false, null, frozenBetweenRequests: false),
            inProcess, jobStore: null, progressStore, []);

        var jobId = await service.QueueImportAsync(StagedRequest(), 1024);

        jobId.Should().Be("in-process-job");
        inProcess.QueuedRequests.Should().ContainSingle();
    }

    [UnitTest]
    public async Task QueueImportAsync_OnLambdaWithoutRunner_Refuses()
    {
        var progressStore = new AcceptingInMemoryProgressStore();
        var inProcess = new ProgressReadingImportJobService(progressStore);
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(false, null, frozenBetweenRequests: true),
            inProcess, jobStore: null, progressStore, []);

        var act = () => service.QueueImportAsync(StagedRequest(), 1024);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Background import service not available*");
        inProcess.QueuedRequests.Should().BeEmpty();
    }

    [UnitTest]
    public async Task QueueImportAsync_WhenDurableImportQueueIsFull_ThrowsQueueFull()
    {
        var jobStore = new InMemoryExecutionJobStore();
        var progressStore = new AcceptingInMemoryProgressStore();
        var queue = Substitute.For<IJobQueue>();
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(true, null, frozenBetweenRequests: false),
            new ProgressReadingImportJobService(progressStore), jobStore, progressStore, [], queue,
            new ImportLimits { MaxConcurrentBackgroundJobs = 1, MaxBackgroundJobQueueDepth = 1 });

        await service.QueueImportAsync(StagedRequest(), 1);
        await service.QueueImportAsync(StagedRequest(), 1);
        var act = () => service.QueueImportAsync(StagedRequest(), 1);

        await act.Should().ThrowAsync<ImportJobQueueFullException>();
        await queue.Received(2).EnqueueAsync(Arg.Any<string>(), Arg.Any<OperationPriority>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task GetActiveJobsAsync_DropsDurableJobsWhoseExecutionRecordEnded()
    {
        var jobStore = new InMemoryExecutionJobStore();
        var progressStore = new AcceptingInMemoryProgressStore();
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(true, null, frozenBetweenRequests: false),
            new ProgressReadingImportJobService(progressStore), jobStore, progressStore, [], Substitute.For<IJobQueue>());
        var live = await service.QueueImportAsync(StagedRequest(), 1);
        var dead = await service.QueueImportAsync(StagedRequest(), 1);
        await jobStore.SetAsync((await jobStore.GetAsync(dead))! with { Status = ExecutionJobStatus.Failed });

        var active = await service.GetActiveJobsAsync();

        active.Select(p => p.JobId).Should().Equal(live);
    }

    [UnitTest]
    public async Task GetProgressAsync_WhenExecutionRecordFailedWithoutTerminalDocument_ReportsFailed()
    {
        var jobStore = new InMemoryExecutionJobStore();
        var progressStore = new AcceptingInMemoryProgressStore();
        var backend = new StubBatchComputeBackend(BatchBackendName, BatchComputeTargetKind.AwsBatch);
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(true, GpBatchWorkload(), frozenBetweenRequests: true),
            new ProgressReadingImportJobService(progressStore), jobStore, progressStore, [backend]);
        var jobId = await service.QueueImportAsync(StagedRequest(), 2048);

        // The worker died mid-import: the document says processing, the reconciler failed the record.
        var processing = (await progressStore.GetProgressAsync<ImportProgress>(jobId))! with { Status = ImportStatus.Processing };
        await progressStore.SetProgressAsync(jobId, processing);
        var record = (await jobStore.GetAsync(jobId))!;
        await jobStore.SetAsync(record with
        {
            Status = ExecutionJobStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Failed (heartbeat expired)",
        });

        var progress = await service.GetProgressAsync(jobId);

        progress!.Status.Should().Be(ImportStatus.Failed);
        progress.CompletedAt.Should().NotBeNull();
        progress.Runner.Should().Be(ImportJobRunners.Batch);
    }

    [UnitTest]
    public async Task CancelJobAsync_UnclaimedLocalJob_CancelsRecordAndDocument()
    {
        var jobStore = new InMemoryExecutionJobStore();
        var progressStore = new AcceptingInMemoryProgressStore();
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(true, null, frozenBetweenRequests: false),
            new ProgressReadingImportJobService(progressStore), jobStore, progressStore, [], Substitute.For<IJobQueue>());
        var jobId = await service.QueueImportAsync(StagedRequest(), 2048);

        (await service.CancelJobAsync(jobId)).Should().BeTrue();

        (await jobStore.GetAsync(jobId))!.Status.Should().Be(ExecutionJobStatus.Cancelled);
        (await service.GetProgressAsync(jobId))!.Status.Should().Be(ImportStatus.Cancelled);
        (await service.CancelJobAsync(jobId)).Should().BeFalse("a terminal job cannot be cancelled again");
    }

    [UnitTest]
    public async Task CancelJobAsync_RemoteJobWithConcurrentVersionBump_StampsBeforeCancelAndRetriesCas()
    {
        var jobStore = new InMemoryExecutionJobStore(enforceVersionCas: true);
        var progressStore = new AcceptingInMemoryProgressStore();
        DateTimeOffset? stampedAtDuringCancel = null;
        string? observedPhaseDuringCancel = null;
        var backend = new StubBatchComputeBackend(BatchBackendName, BatchComputeTargetKind.AwsBatch)
        {
            OnCancelAsync = async job =>
            {
                stampedAtDuringCancel = job.CancellationRequestedAt;
                var persisted = (await jobStore.GetAsync(job.OperationId))!;
                persisted.CancellationRequestedAt.Should().NotBeNull(
                    "CancellationRequestedAt must be persisted before invoking backend.CancelAsync");
                // Simulate a concurrent worker heartbeat/phase update bumping Version while cancel is in flight.
                (await jobStore.TrySetAsync(persisted with
                {
                    CurrentPhase = "Uploading batch",
                    LastHeartbeatAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                })).Should().BeTrue();
                observedPhaseDuringCancel = (await jobStore.GetAsync(job.OperationId))!.CurrentPhase;
            },
        };
        var service = CreateService(
            BackgroundImportRunnerDecision.Decide(true, GpBatchWorkload(), frozenBetweenRequests: true),
            new ProgressReadingImportJobService(progressStore), jobStore, progressStore, [backend]);
        var jobId = await service.QueueImportAsync(StagedRequest(), 2048);

        (await service.CancelJobAsync(jobId)).Should().BeTrue();

        stampedAtDuringCancel.Should().NotBeNull();
        observedPhaseDuringCancel.Should().Be("Uploading batch");
        var finalJob = (await jobStore.GetAsync(jobId))!;
        finalJob.Status.Should().Be(ExecutionJobStatus.Cancelled);
        finalJob.CancellationRequestedAt.Should().Be(stampedAtDuringCancel);
        (await service.GetProgressAsync(jobId))!.Status.Should().Be(ImportStatus.Cancelled);
    }

    [UnitTest]
    public async Task CancelJobAsync_AfterTheImportReceiptCompleted_IsRefused()
    {
        var jobStore = new InMemoryExecutionJobStore();
        var progressStore = new AcceptingInMemoryProgressStore();
        using var service = CreateService(
            BackgroundImportRunnerDecision.Decide(true, null, frozenBetweenRequests: false),
            new ProgressReadingImportJobService(progressStore), jobStore, progressStore, [], Substitute.For<IJobQueue>());
        var jobId = await service.QueueImportAsync(StagedRequest(), 2048);
        var queued = await progressStore.GetProgressAsync<ImportProgress>(jobId);
        await progressStore.SetProgressAsync(jobId, queued! with { Status = ImportStatus.Completed, CompletedAt = DateTimeOffset.UtcNow });

        (await service.CancelJobAsync(jobId)).Should().BeFalse("the import already committed");

        (await jobStore.GetAsync(jobId))!.CancellationRequestedAt.Should().BeNull();
    }

    [UnitTest]
    public void FileImportJobParameters_RoundTripTheStagedRequest()
    {
        var request = StagedRequest();
        var parameters = FileImportJobParameters.Build(request, 42);

        FileImportJobParameters.TryParse(parameters, out var parsed, out var size, out var error).Should().BeTrue(error);

        size.Should().Be(42);
        parsed.Should().BeEquivalentTo(request);
    }

    [UnitTest]
    public void FileImportJobParameters_RefuseALocalOnlySource()
    {
        var act = () => FileImportJobParameters.Build(
            new ImportRequest { LocalFilePath = "/tmp/x.geojson", FileName = "x.geojson", TableName = "x" }, 1);

        act.Should().Throw<InvalidOperationException>().WithMessage("*shared file storage*");
    }

    private static DurableImportJobService CreateService(
        BackgroundImportRunnerDecision decision,
        IImportJobService inProcess,
        IExecutionJobStore? jobStore,
        IUniversalProgressStore progressStore,
        IEnumerable<IBatchComputeBackend> backends,
        IJobQueue? queue = null,
        ImportLimits? limits = null)
    {
        var importService = Substitute.For<IFileImportService>();
        importService.DetectFormat(Arg.Any<string>()).Returns(SupportedFileFormat.GeoJson);
        importService.Limits.Returns(limits ?? new ImportLimits());
        var services = new ServiceCollection();
        services.AddScoped(_ => importService);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var identity = Substitute.For<IInstanceIdentity>();
        identity.InstanceId.Returns("api-instance-1");

        return new DurableImportJobService(
            inProcess,
            decision,
            progressStore,
            scopeFactory,
            backends,
            NullLogger<DurableImportJobService>.Instance,
            jobStore,
            queue,
            identity);
    }

    // ----- Test doubles -----------------------------------------------------

    private sealed class ProgressReadingImportJobService(IUniversalProgressStore progressStore) : IImportJobService
    {
        public List<ImportRequest> QueuedRequests { get; } = [];

        public Task<string> QueueImportAsync(ImportRequest request, long fileSize, CancellationToken cancellationToken = default)
        {
            QueuedRequests.Add(request);
            return Task.FromResult("in-process-job");
        }

        public Task<ImportProgress?> GetProgressAsync(string jobId, CancellationToken cancellationToken = default)
            => progressStore.GetProgressAsync<ImportProgress>(jobId, cancellationToken);

        public Task<bool> CancelJobAsync(string jobId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<ImportProgress>> GetActiveJobsAsync(CancellationToken cancellationToken = default)
            => progressStore.GetActiveOperationsAsync<ImportProgress>(OperationType.Import, cancellationToken);
    }

    private sealed class StubBatchComputeBackend(string name, BatchComputeTargetKind targetKind) : IBatchComputeBackend
    {
        public int StartCalls { get; private set; }
        public Func<ExecutionJobRecord, Task>? OnCancelAsync { get; init; }

        public string BackendName => name;

        public BatchComputeTargetKind TargetKind => targetKind;

        public Task<BatchComputeBackendCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new BatchComputeBackendCapabilities { SupportsCancellation = true, SupportsProgressPolling = true });

        public Task<BatchComputeSubmissionResult> StartAsync(ExecutionJobRecord job, CancellationToken cancellationToken = default)
        {
            StartCalls++;
            return Task.FromResult(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Queued,
                ProviderOperationId = "provider-1",
            });
        }

        public Task<BatchComputeObservation> ObserveAsync(ExecutionJobRecord job, CancellationToken cancellationToken = default)
            => Task.FromResult(new BatchComputeObservation { Status = job.Status, ProviderOperationId = job.ProviderOperationId });

        public async Task<BatchComputeObservation> CancelAsync(ExecutionJobRecord job, CancellationToken cancellationToken = default)
        {
            if (OnCancelAsync is not null)
            {
                await OnCancelAsync(job).ConfigureAwait(false);
            }

            return new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled, ProviderOperationId = job.ProviderOperationId };
        }
    }

    private sealed class InMemoryExecutionJobStore(bool enforceVersionCas = false) : IExecutionJobStore
    {
        private readonly object _gate = new();
        private readonly ConcurrentDictionary<string, ExecutionJobRecord> _records = new(StringComparer.Ordinal);

        public Task<bool> TryCreateAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(_records.TryAdd(job.OperationId, enforceVersionCas ? job with { Version = 1 } : job));

        public Task<ExecutionJobRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_records.TryGetValue(operationId, out var record) ? record : null);

        public Task SetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _records[job.OperationId] = enforceVersionCas ? job with { Version = job.Version + 1 } : job;
            }
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (enforceVersionCas && (!_records.TryGetValue(job.OperationId, out var existing) || existing.Version != job.Version))
                {
                    return Task.FromResult(false);
                }

                _records[job.OperationId] = enforceVersionCas ? job with { Version = job.Version + 1 } : job;
                return Task.FromResult(true);
            }
        }

        public Task<ExecutionJobPage> QueryAsync(ExecutionJobQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new ExecutionJobPage { Items = _records.Values.ToArray() });

        public Task<IReadOnlyList<ExecutionJobRecord>> ListActiveAsync(ExecutionJobKind? kind = null, int? limit = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ExecutionJobRecord>>(_records.Values.ToArray());

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
