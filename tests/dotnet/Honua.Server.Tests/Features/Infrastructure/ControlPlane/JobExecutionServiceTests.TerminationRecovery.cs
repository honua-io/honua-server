// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    [UnitTheory]
    [InlineData("Job execution timed out.")]
    [InlineData("Worker drain deadline expired.")]
    public async Task Termination_ReceiptUnavailableThenAbsent_NeverRestartsImport(string reason)
    {
        var durable = CreateProvisioningJob() with { RetryPolicy = new JobRetryPolicy { MaxAttempts = 3 } };
        var workerId = durable.ClaimedBy!;
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(durable.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => { durable = call.Arg<ExecutionJobRecord>(); return true; });
        var executor = Substitute.For<IJobExecutor, IJobOutcomeRecoveryExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        var recovery = (IJobOutcomeRecoveryExecutor)executor;
        var lookupCount = 0;
        recovery.RecoverOutcomeAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++lookupCount == 1
                ? Task.FromException<JobExecutionResult?>(new IOException("Receipt store unavailable"))
                : Task.FromResult<JobExecutionResult?>(null));
        using var service = new JobExecutionService(Substitute.For<IJobQueue>(), store, [executor],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);
        var terminate = typeof(JobExecutionService).GetMethod("TerminateJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var terminationType = typeof(JobExecutionService).GetNestedType("JobTermination", BindingFlags.NonPublic)!;
        var termination = Activator.CreateInstance(terminationType,
            durable.OperationId, workerId, ExecutionJobStatus.Failed, reason)!;
        await (Task)terminate.Invoke(service, [termination, CancellationToken.None])!;

        Assert.Equal(ExecutionJobStatus.Queued, durable.Status);
        Assert.Equal(1, durable.RetryPolicy!.MaxAttempts);
        durable = durable with { Status = ExecutionJobStatus.Provisioning, ClaimedBy = workerId, AttemptCount = 2 };
        await InvokeProcessJobAsync(service, durable.OperationId, workerId);

        Assert.Equal(ExecutionJobStatus.Failed, durable.Status);
        Assert.Equal(2, lookupCount);
        await executor.DidNotReceive().ExecuteAsync(Arg.Any<ExecutionJobRecord>(),
            Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Termination_OperatorCancelStampsTheRecordFirst_RetriesAndEndsCancelled()
    {
        var durable = CreateProvisioningJob() with { Status = ExecutionJobStatus.Running };
        var workerId = durable.ClaimedBy!;
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(durable.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        var writes = 0;
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (++writes == 1)
                {
                    // The cancel request's stamp lands between the worker's read and its terminal write.
                    durable = durable with { CancellationRequestedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
                    return false;
                }

                durable = call.Arg<ExecutionJobRecord>();
                return true;
            });
        using var service = new JobExecutionService(Substitute.For<IJobQueue>(), store, [],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);
        var terminate = typeof(JobExecutionService).GetMethod("TerminateJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var terminationType = typeof(JobExecutionService).GetNestedType("JobTermination", BindingFlags.NonPublic)!;
        var termination = Activator.CreateInstance(terminationType,
            durable.OperationId, workerId, ExecutionJobStatus.Cancelled, "Cancelled by operator.")!;

        await (Task)terminate.Invoke(service, [termination, CancellationToken.None])!;

        Assert.Equal(2, writes);
        Assert.Equal(ExecutionJobStatus.Cancelled, durable.Status);
        Assert.NotNull(durable.CancellationRequestedAt);
    }

    [UnitTest]
    public async Task Termination_RecordMovedToALaterAttempt_LeavesTheNewAttemptRunning()
    {
        var durable = CreateProvisioningJob() with { Status = ExecutionJobStatus.Running };
        var workerId = durable.ClaimedBy!;
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(durable.OperationId, Arg.Any<CancellationToken>()).Returns(_ => durable);
        var writes = 0;
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                writes++;
                // The same worker re-claimed the job for its next attempt before the first terminal write landed.
                durable = durable with { AttemptCount = durable.AttemptCount + 1, ClaimedAt = DateTimeOffset.UtcNow };
                return false;
            });
        using var service = new JobExecutionService(Substitute.For<IJobQueue>(), store, [],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);
        var terminate = typeof(JobExecutionService).GetMethod("TerminateJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var terminationType = typeof(JobExecutionService).GetNestedType("JobTermination", BindingFlags.NonPublic)!;
        var termination = Activator.CreateInstance(terminationType,
            durable.OperationId, workerId, ExecutionJobStatus.Cancelled, "Cancelled by operator.")!;

        await (Task)terminate.Invoke(service, [termination, CancellationToken.None])!;

        Assert.Equal(1, writes);
        Assert.Equal(ExecutionJobStatus.Running, durable.Status);
    }

    [UnitTest]
    public void Finalization_WorkerSucceedsWhileATimeoutCancelIsPending_EndsFailedWithTheTimeout()
    {
        var error = $"{ExecutionJobCancellationHelper.TimeoutErrorPrefix}00:01:00.";
        var timedOut = CreateProvisioningJob() with
        {
            Status = ExecutionJobStatus.Running,
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            ErrorMessage = error
        };
        using var service = new JobExecutionService(Substitute.For<IJobQueue>(), Substitute.For<IExecutionJobStore>(), [],
            new ExecutionJobCancellationTokens(), [], null, NullLogger<JobExecutionService>.Instance);
        var build = typeof(JobExecutionService).GetMethod("BuildFinalRecord", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var (final, _) = ((ExecutionJobRecord, ExecutionJobStatus))build.Invoke(
            service, [timedOut.OperationId, timedOut, JobExecutionResult.Succeeded()])!;

        Assert.Equal(ExecutionJobStatus.Failed, final.Status);
        Assert.Equal(error, final.ErrorMessage);
    }

    [UnitTest]
    public void Termination_OperatorCancelsAJobWithAnExpiredLicense_EndsFailedWithoutItsArtifacts()
    {
        var expired = CreateProvisioningJob() with
        {
            Status = ExecutionJobStatus.Running,
            CancellationRequestedAt = DateTimeOffset.UtcNow,
            ErrorMessage = ExecutionJobCancellationHelper.LicenseExpiredError,
            ArtifactReferences = ["artifact-1"],
            PercentComplete = 50
        };
        var terminationType = typeof(JobExecutionService).GetNestedType("JobTermination", BindingFlags.NonPublic)!;
        var termination = Activator.CreateInstance(terminationType,
            expired.OperationId, expired.ClaimedBy, ExecutionJobStatus.Cancelled, "Cancelled by operator.")!;
        var create = typeof(JobExecutionService).GetMethod("CreateTerminatedJob", BindingFlags.NonPublic | BindingFlags.Static)!;

        var terminated = (ExecutionJobRecord)create.Invoke(null, [expired, termination])!;

        Assert.Equal(ExecutionJobStatus.Failed, terminated.Status);
        Assert.Equal(ExecutionJobCancellationHelper.LicenseExpiredError, terminated.ErrorMessage);
        Assert.Empty(terminated.ArtifactReferences);
        Assert.Null(terminated.PercentComplete);
    }
}
