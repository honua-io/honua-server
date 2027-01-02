// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class LocalProcessPoolBatchComputeBackendTests
{
    [UnitTest]
    public async Task CancelAsync_AlreadyFailedTrackedProcess_PreservesFailureMessageAndEvictsExecution()
    {
        using var backend = CreateSingleSlotShellAndSleepBackend();
        var job = CreateJob("job-cancel-already-failed", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = ShPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "-c",
            [LocalProcessParameterKeys.ArgumentPrefix + "1"] = "echo 'boom-stderr-detail' >&2; exit 7"
        });
        var start = await backend.StartAsync(job);
        await WaitForSlotReleaseViaProbeAsync(backend, "probe-after-failed");
        backend.TrackedExecutionCount.Should().Be(1);

        var running = job with { Status = ExecutionJobStatus.Running, ProviderOperationId = start.ProviderOperationId };
        var cancel = await backend.CancelAsync(running);
        cancel.Status.Should().Be(ExecutionJobStatus.Failed);
        cancel.Message.Should().Contain("exited with code 7").And.Contain("boom-stderr-detail");
        backend.TrackedExecutionCount.Should().Be(0);

        var followUp = await backend.ObserveAsync(running);
        followUp.Status.Should().Be(ExecutionJobStatus.Failed);
        followUp.Message.Should().Contain("exited with code 7").And.Contain("boom-stderr-detail");
    }

    [UnitTest]
    public async Task CancelAsync_AlreadySucceededTrackedProcess_PreservesSucceeded100PercentAndEvictsExecution()
    {
        using var backend = CreateSingleSlotShellAndSleepBackend();
        var job = CreateJob("job-cancel-already-succeeded", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });
        var start = await backend.StartAsync(job);
        await WaitForSlotReleaseViaProbeAsync(backend, "probe-after-succeeded");
        backend.TrackedExecutionCount.Should().Be(1);

        var cancel = await backend.CancelAsync(job with
        {
            Status = ExecutionJobStatus.Running,
            PercentComplete = 25,
            ProviderOperationId = start.ProviderOperationId
        });
        cancel.Status.Should().Be(ExecutionJobStatus.Succeeded);
        cancel.PercentComplete.Should().Be(100);
        cancel.Message.Should().Be("Local process completed successfully.");
        backend.TrackedExecutionCount.Should().Be(0);
    }

    [UnitTest]
    public async Task CancelAsync_AlreadyEvictedTerminalOutcomes_ReturnsPreservedOutcomeInsteadOfCancelled()
    {
        var succeeded = await CancelAfterEvictionAsync("job-cancel-evicted-succeeded", "0", 40);
        succeeded.Status.Should().Be(ExecutionJobStatus.Succeeded);
        succeeded.PercentComplete.Should().Be(100);
        succeeded.Message.Should().Be("Local process completed successfully.");

        var failed = await CancelAfterEvictionAsync("job-cancel-evicted-failed", "not-a-number", null);
        failed.Status.Should().Be(ExecutionJobStatus.Failed);
        failed.Message.Should().Contain("exited with code");
    }

    [UnitTest]
    public async Task CancelAsync_QueuedRetryAfterObservedFailure_ReturnsCancelledInsteadOfPreviousFailure()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-cancel-queued-retry", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "not-a-number"
        });

        var start = await backend.StartAsync(job);
        start.Status.Should().Be(ExecutionJobStatus.Running);
        var terminal = await WaitForTerminalAsync(backend, job with
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = start.ProviderOperationId
        });
        terminal.Status.Should().Be(ExecutionJobStatus.Failed);

        var cancel = await backend.CancelAsync(job with
        {
            Status = ExecutionJobStatus.Queued,
            ProviderOperationId = null,
            AttemptCount = 1
        });
        cancel.Status.Should().Be(ExecutionJobStatus.Cancelled);
        cancel.Message.Should().NotContain("exited with code");
    }

    private static async Task<BatchComputeObservation> CancelAfterEvictionAsync(
        string operationId, string sleepArgument, double? percentComplete)
    {
        var workingRoot = Path.Join(Path.GetTempPath(), $"honua-lpp-cancel-evict-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingRoot);
        try
        {
            using var backend = CreateRetentionBackendInRoot(workingRoot, TimeSpan.FromMilliseconds(50));
            var job = CreateJob(operationId, new Dictionary<string, string>
            {
                [LocalProcessParameterKeys.Executable] = SleepPath,
                [LocalProcessParameterKeys.ArgumentPrefix + "0"] = sleepArgument
            });
            var start = await backend.StartAsync(job);
            await WaitForEvictionAsync(backend, Path.Join(workingRoot, operationId));
            backend.TrackedExecutionCount.Should().Be(0);
            return await backend.CancelAsync(job with
            {
                Status = ExecutionJobStatus.Running,
                PercentComplete = percentComplete,
                ProviderOperationId = start.ProviderOperationId
            });
        }
        finally
        {
            DeleteDirectoryIfExists(workingRoot);
        }
    }

    private static LocalProcessPoolBatchComputeBackend CreateSingleSlotShellAndSleepBackend() => CreateBackend(
        maxConcurrent: 1,
        workerContracts:
        [
            new LocalProcessWorkerContractOptions { Executable = ShPath, ArgumentPrefix = ["-c"], MaxSupportedContractVersion = 1 },
            new LocalProcessWorkerContractOptions { Executable = SleepPath, IsSelfContained = true, MaxSupportedContractVersion = 1 }
        ]);

    private static async Task WaitForSlotReleaseViaProbeAsync(LocalProcessPoolBatchComputeBackend backend, string probeId)
    {
        var probe = CreateJob(probeId, new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            var start = await backend.StartAsync(probe);
            if (start.Status == ExecutionJobStatus.Running)
            {
                await WaitForTerminalAsync(backend, probe with { Status = ExecutionJobStatus.Running, ProviderOperationId = start.ProviderOperationId });
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The single local process pool slot was not released within 15 seconds.");
    }
}
