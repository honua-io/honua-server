// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

// The process exits 0 when the durable record does not depend on this provider job, so a provider-native retry does not race the reconciler.
internal sealed partial class ExecutionWorkerExitState(
    ExecutionWorkerLaunch launch,
    IExecutionJobStore jobStore,
    ILogger<ExecutionWorkerExitState> logger)
{
    private static readonly TimeSpan FinalReadTimeout = TimeSpan.FromSeconds(10);

    public async Task<int> ResolveAsync()
    {
        ExecutionJobRecord? job;
        try
        {
            using var timeout = new CancellationTokenSource(FinalReadTimeout);
            job = await jobStore.GetAsync(launch.OperationId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Deliberately broad: an unreadable store must still let the worker exit, and nonzero
            // lets the provider's failure drive the reconciler.
            Log.FinalReadFailed(logger, launch.OperationId, ex);
            return 1;
        }

        var exitCode = Resolve(launch, job);
        Log.ExitCodeResolved(logger, launch.OperationId, job?.Status.ToString() ?? "missing", exitCode);
        return exitCode;
    }

    internal static int Resolve(ExecutionWorkerLaunch launch, ExecutionJobRecord? job)
    {
        if (job is null)
        {
            return 1;
        }

        if (job.Status.IsTerminal())
        {
            return 0;
        }

        if (launch.ExecutionAttempt is { } attempt && job.AttemptCount != attempt)
        {
            return job.AttemptCount > attempt ? 0 : 1;
        }

        var handedBack = job.Status == ExecutionJobStatus.Queued
            && job.ClaimedBy is null
            && string.IsNullOrEmpty(job.ProviderOperationId)
            && job.NextRetryAt.HasValue;
        return handedBack ? 0 : 1;
    }

    private static partial class Log
    {
        [LoggerMessage(9491, LogLevel.Information,
            "Execution worker leaves operation {OperationId} in durable status {Status}; exit code {ExitCode}")]
        public static partial void ExitCodeResolved(ILogger logger, string operationId, string status, int exitCode);

        [LoggerMessage(9493, LogLevel.Warning, "Execution worker could not read the final state of operation {OperationId}")]
        public static partial void FinalReadFailed(ILogger logger, string operationId, Exception exception);
    }
}

internal sealed partial class ExecutionWorkerLifetimeService(
    ExecutionWorkerLaunch launch,
    AssignedExecutionJobQueue assignedQueue,
    IHostApplicationLifetime applicationLifetime,
    ILogger<ExecutionWorkerLifetimeService> logger) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Log.ProfileSelected(
            logger,
            nameof(HostCompositionProfile.ExecutionWorker),
            launch.OperationId,
            launch.ExecutionAttempt?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(unspecified)",
            launch.JobKind?.ToString() ?? "(unspecified)",
            launch.WorkloadName ?? launch.WorkloadId ?? "(unspecified)",
            launch.ContractVersion);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var outcome = await assignedQueue.Completion.WaitAsync(stoppingToken).ConfigureAwait(false);
            Log.WorkerFinished(logger, launch.OperationId, outcome.ToString());
            applicationLifetime.StopApplication();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The provider is stopping the worker underneath the job; the execution loop (stopped
            // after this service) cancels it and hands the attempt back for resubmission.
            assignedQueue.MarkStopped();
            Log.WorkerInterrupted(logger, launch.OperationId);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9490, LogLevel.Information,
            "Host composition profile {Profile}: running only execution job {OperationId} attempt {Attempt} (kind {JobKind}, workload {Workload}, contract v{ContractVersion}); "
            + "job dispatch, batch submission, control-plane reconcilers, the proposal gateway, scheduled background services and the HTTP surface are not composed")]
        public static partial void ProfileSelected(
            ILogger logger,
            string profile,
            string operationId,
            string attempt,
            string jobKind,
            string workload,
            int contractVersion);

        [LoggerMessage(9496, LogLevel.Information, "Execution worker finished operation {OperationId}: claim outcome {Outcome}")]
        public static partial void WorkerFinished(ILogger logger, string operationId, string outcome);

        [LoggerMessage(9492, LogLevel.Warning,
            "Execution worker stopped before operation {OperationId} finished; the attempt is handed back for resubmission")]
        public static partial void WorkerInterrupted(ILogger logger, string operationId);
    }
}
