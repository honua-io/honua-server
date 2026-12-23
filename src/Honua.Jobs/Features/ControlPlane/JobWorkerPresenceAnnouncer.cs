// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

// Runs beside a JobExecutionService that polls the shared queue. A run-to-completion worker takes only
// the job it was launched for, so it does not announce itself.
internal sealed partial class JobWorkerPresenceAnnouncer(
    IEnumerable<IJobExecutor> executors,
    ILogger<JobWorkerPresenceAnnouncer> logger,
    IJobWorkerPresence? presence = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (presence is null)
        {
            return;
        }

        try
        {
            while (true)
            {
                var announced = await TryAnnounceAsync(presence, stoppingToken).ConfigureAwait(false);
                await Task.Delay(
                    announced ? JobWorkerPresenceTiming.AnnounceInterval : JobWorkerPresenceTiming.AnnounceRetryInterval,
                    stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown ends the announcements.
        }
    }

    // A worker can start before the server has created the table, so a failed announcement is repeated.
    internal async Task<bool> TryAnnounceAsync(IJobWorkerPresence target, CancellationToken cancellationToken)
    {
        try
        {
            await target.AnnounceAsync(ClaimableProfiles(), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            AnnouncementFailed(logger, exception);
            return false;
        }
    }

    private string[] ClaimableProfiles()
        => executors
            .SelectMany(static executor => executor.AcceptedRuntimeProfiles is { Count: > 0 } profiles
                ? profiles
                : RuntimeProfiles.DefaultAccepted)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    [LoggerMessage(Level = LogLevel.Warning, Message = "This worker could not announce the runtime profiles it serves; it tries again shortly.")]
    private static partial void AnnouncementFailed(ILogger logger, Exception exception);
}
