// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class JobAttemptFailureLogTests
{
    [UnitTest]
    public async Task Reconcile_RetryableRemoteFailure_LogsAttemptDetailsAndClearsRecordError()
    {
        var stored = CreateRetryableRemoteJob();
        var jobStore = CreateJobStore(stored, value => stored = value);
        var backend = CreateRetryBackend();
        var logged = new List<ExecutionLogEntry>();
        var logStore = CreateRecordingLogStore(logged);
        var reconciler = new ExecutionJobReconciler(
            jobStore, [backend], Substitute.For<IUniversalProgressStore>(), NullLogger<ExecutionJobReconciler>.Instance)
        {
            LogStore = logStore,
        };

        await reconciler.ReconcileExecutionJobAsync(stored.OperationId);

        stored.Status.Should().Be(ExecutionJobStatus.Queued);
        stored.ErrorMessage.Should().BeNull();
        stored.ErrorCode.Should().BeNull();
        var entry = logged.Should().ContainSingle().Subject;
        entry.Phase.Should().Be("attempt-failed");
        entry.Message.Should().Contain("Attempt 1 of 3 failed").And.Contain("OutOfMemoryError").And.Contain("CONTAINER_OOM");
        entry.Metadata!["attempt"].Should().Be(1.ToString(CultureInfo.InvariantCulture));
        entry.Metadata["attempt.max"].Should().Be(3.ToString(CultureInfo.InvariantCulture));
        entry.Metadata["error.code"].Should().Be("CONTAINER_OOM");
        entry.Metadata["failure.reason"].Should().Contain("OutOfMemoryError");
    }

    [UnitTest]
    public async Task ObserveAsync_FailedAwsBatchJobWithContainerReason_IncludesReasonInMessage()
    {
        var state = new AwsBatchJobState
        {
            JobId = "job-42",
            Status = "FAILED",
            StatusReason = "Essential container in task exited",
            ContainerReason = "OutOfMemoryError: Container killed due to memory usage",
            ExitCode = 137,
        };
        var client = Substitute.For<IAwsBatchJobClient>();
        client.DescribeJobAsync("job-42", Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<AwsBatchJobState?>(state));
        var backend = new AwsBatchComputeBackend(client, NullLogger<AwsBatchComputeBackend>.Instance);
        var job = CreateRetryableRemoteJob() with
        {
            OperationId = "op-aws-1",
            ProviderOperationId = "job-42",
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadId = "buffer",
                WorkloadName = "buffer-tool",
                Backend = AwsBatchComputeBackend.AdapterBackendName,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Parameters = new Dictionary<string, string> { [AwsBatchParameterKeys.Region] = "us-east-1" },
            },
        };

        var observation = await backend.ObserveAsync(job);

        observation.Status.Should().Be(ExecutionJobStatus.Failed);
        observation.Message.Should().Contain("Essential container in task exited");
        observation.Message.Should().Contain("OutOfMemoryError: Container killed due to memory usage");
    }

    private static ExecutionJobRecord CreateRetryableRemoteJob() => new()
    {
        OperationId = "op-remote-retry",
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
        UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        Status = ExecutionJobStatus.Running,
        AttemptCount = 1,
        ProviderOperationId = "batch-123",
        ErrorCode = "CONTAINER_OOM",
        RetryPolicy = new JobRetryPolicy { MaxAttempts = 3, BaseDelay = TimeSpan.FromSeconds(1) },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadId = "buffer",
            WorkloadName = "buffer-tool",
            Backend = "aws-batch",
            TargetKind = BatchComputeTargetKind.AwsBatch,
        },
        Audit = new OperationAuditInfo { RequestedBy = "user", CorrelationId = "corr-1" },
    };

    private static IExecutionJobStore CreateJobStore(ExecutionJobRecord initial, Action<ExecutionJobRecord> onUpdate)
    {
        var current = initial;
        var store = Substitute.For<IExecutionJobStore>();
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.GetAsync(initial.OperationId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<ExecutionJobRecord?>(current));
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                current = call.Arg<ExecutionJobRecord>();
                onUpdate(current);
                return Task.FromResult(true);
            });
        return store;
    }

    private static IBatchComputeBackend CreateRetryBackend()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities
            {
                SupportsRetry = true,
            });
        backend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Failed,
                IsRetryable = true,
                Message = "AWS Batch job 'batch-123' status=FAILED: Essential container exited (container: OutOfMemoryError)",
            });
        return backend;
    }

    private static IExecutionLogStore CreateRecordingLogStore(List<ExecutionLogEntry> logged)
    {
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.AppendAsync(Arg.Any<string>(), Arg.Any<ExecutionLogEntry>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                logged.Add(call.Arg<ExecutionLogEntry>());
                return Task.CompletedTask;
            });
        return logStore;
    }
}
