// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Scene;

// Deletes stored scene output that no scene can serve any more: the objects of jobs that failed after
// their upload, of scenes that were deleted or replaced, and of jobs whose process stopped before it
// closed them.
internal sealed partial class SceneStorageReclaimer(
    ISceneJobLedger ledger,
    TimeProvider clock,
    ILogger<SceneStorageReclaimer> logger,
    ICloudFileStorage? storage = null) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private const int OutputsPerSweep = 100;

    private const int ObjectsPerPage = 1000;

    // Readers that resolved a scene just before it stopped being served finish within this time.
    public TimeSpan Grace { get; init; } = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (storage is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown interrupts a pending timer or sweep.
        }
    }

    internal async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        if (storage is null)
        {
            return 0;
        }

        IReadOnlyList<SceneStoredOutput> outputs;
        try
        {
            outputs = await ledger.ListReclaimableOutputAsync(Grace, OutputsPerSweep, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogSweepFailed(logger, ex);
            return 0;
        }

        var reclaimed = 0;
        foreach (var output in outputs)
        {
            if (await TryReclaimAsync(storage, output, cancellationToken).ConfigureAwait(false))
            {
                reclaimed++;
            }
        }

        return reclaimed;
    }

    private async Task<bool> TryReclaimAsync(
        ICloudFileStorage objects,
        SceneStoredOutput output,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await ledger.TryClaimUnservedOutputAsync(output.JobId, Grace, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            if (!await DeletePrefixAsync(objects, output.StoragePrefix, cancellationToken).ConfigureAwait(false))
            {
                LogObjectsRemain(logger, output.JobId);
                return false;
            }

            await ledger.MarkReclaimedAsync(output.JobId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogReclaimFailed(logger, output.JobId, ex);
            return false;
        }
    }

    // The recorded prefix carries the provider's key prefix, which listing adds again. Returns true once
    // nothing is left under the prefix.
    private static async Task<bool> DeletePrefixAsync(
        ICloudFileStorage objects,
        string prefix,
        CancellationToken cancellationToken)
    {
        var keyPrefix = objects.ObjectKeyPrefix ?? string.Empty;
        var folder = prefix.StartsWith(keyPrefix, StringComparison.Ordinal) ? prefix[keyPrefix.Length..] : prefix;
        while (true)
        {
            var page = await objects.ListFilesAsync(folder, ObjectsPerPage, includeMetadata: false, cancellationToken)
                .ConfigureAwait(false);
            if (page.Count == 0)
            {
                return true;
            }

            var deleted = 0;
            foreach (var file in page)
            {
                deleted += await objects.DeleteAsync(file.FileId, cancellationToken).ConfigureAwait(false) ? 1 : 0;
            }

            if (deleted == 0)
            {
                return false;
            }
        }
    }

    [LoggerMessage(EventId = 8535, Level = LogLevel.Warning,
        Message = "Unserved scene output could not be listed; the next sweep tries again.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 8536, Level = LogLevel.Warning,
        Message = "Stored output of scene job {JobId} could not be deleted; the next sweep tries again.")]
    private static partial void LogReclaimFailed(ILogger logger, Guid jobId, Exception exception);

    [LoggerMessage(EventId = 8537, Level = LogLevel.Warning,
        Message = "Some stored output of scene job {JobId} was not deleted; the next sweep tries again.")]
    private static partial void LogObjectsRemain(ILogger logger, Guid jobId);
}
