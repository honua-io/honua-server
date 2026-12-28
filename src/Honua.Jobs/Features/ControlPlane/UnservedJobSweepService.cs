// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

// Fails queued jobs that no worker in this installation can claim, so they stop holding admission slots.
internal sealed partial class UnservedJobSweepService(
    RuntimeProfileAvailability availability,
    JobExecutionStorage storage,
    JobExecutionCallbacks callbacks,
    ILogger<UnservedJobSweepService> logger,
    IJobWorkerPresence? presence = null) : BackgroundService
{
    // After a database outage or restore every stored announcement is old until the workers repeat theirs,
    // so a job fails only when this many sweeps in a row, with no failed one between them, find no worker.
    internal const int RequiredSightings = 3;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private Dictionary<string, int> _sightings = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (presence is null)
        {
            return;
        }

        try
        {
            // A worker that starts alongside this server needs time to announce itself first.
            await Task.Delay(JobWorkerPresenceTiming.Window, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(SweepInterval);
            do
            {
                await TrySweepAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown ends the sweep loop.
        }
    }

    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (presence is null)
        {
            return;
        }

        var previous = _sightings;
        _sightings = new(StringComparer.Ordinal);
        var configuredProfiles = await availability.ListConfiguredLocalProfilesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var operationId in await presence
            .ListUnservedQueuedJobIdsAsync(configuredProfiles, cancellationToken).ConfigureAwait(false))
        {
            _sightings[operationId] = previous.GetValueOrDefault(operationId) + 1;
        }

        foreach (var (operationId, _) in _sightings.Where(static sighting => sighting.Value >= RequiredSightings))
        {
            try
            {
                var job = await storage.JobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
                if (job?.Status is ExecutionJobStatus.Queued
                    && !await availability.LocalQueueServesAsync(job.Spec.RuntimeProfile, cancellationToken).ConfigureAwait(false))
                {
                    await FailAsync(job, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                UnreadableJobSkipped(logger, operationId, exception);
            }
        }
    }

    private async Task TrySweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SweepAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            SweepFailed(logger, exception);
        }
    }

    private async Task FailAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var failed = job with
        {
            Status = ExecutionJobStatus.Failed,
            UpdatedAt = now,
            CompletedAt = now,
            ErrorMessage = RuntimeProfileAvailability.DescribeMissingWorker(OperationName(job), job.Spec.RuntimeProfile),
            CurrentPhase = "Failed (no worker)"
        };
        if (!await storage.JobStore.TrySetAsync(failed, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        ControlPlaneTelemetry.RecordExecutionTransition(job, failed);
        UnservedJobFailed(logger, failed.OperationId, RuntimeProfiles.Normalize(failed.Spec.RuntimeProfile));
        await RunCleanupAsync(failed.OperationId, () => storage.JobQueue.RemoveAsync(failed.OperationId, CancellationToken.None))
            .ConfigureAwait(false);
        foreach (var callback in callbacks.TerminalCallbacks)
        {
            await RunCleanupAsync(failed.OperationId, () => callback.OnTerminalAsync(failed, CancellationToken.None).AsTask())
                .ConfigureAwait(false);
        }
    }

    private static string OperationName(ExecutionJobRecord job)
        => job.Spec.Parameters.TryGetValue(ExecutionJobParameterKeys.GeoprocessingProcessDefinitions, out var processes)
            && !string.IsNullOrWhiteSpace(processes)
                ? processes
                : job.Spec.WorkloadName;

    // The job is already stored as failed, so one failing follow-up must not stop the others.
    private async Task RunCleanupAsync(string operationId, Func<Task> cleanup)
    {
        try
        {
            await cleanup().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CleanupFailed(logger, operationId, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {OperationId} failed: no worker serves runtime profile {RuntimeProfile}.")]
    private static partial void UnservedJobFailed(ILogger logger, string operationId, string runtimeProfile);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Follow-up work for failed job {OperationId} did not complete.")]
    private static partial void CleanupFailed(ILogger logger, string operationId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping unserved job {OperationId} during sweep because its record could not be read or failed.")]
    private static partial void UnreadableJobSkipped(ILogger logger, string operationId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The sweep for jobs without a worker failed; it runs again at the next interval.")]
    private static partial void SweepFailed(ILogger logger, Exception exception);
}
