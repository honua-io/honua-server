// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.FileStorage;

// Only the server instance that receives an upload can stop it. Any other instance marks the shared progress as
// cancelled, which the receiving instance reads while the upload runs.
internal abstract partial class CloudFileStorageBase
{
    private static readonly TimeSpan _cancellationPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _cancelledProgressLifetime = TimeSpan.FromMinutes(10);

    private async Task<bool> CancelElsewhereAsync(string uploadId, CancellationToken cancellationToken)
    {
        var progress = await ProgressStore.GetProgressAsync(uploadId, cancellationToken).ConfigureAwait(false);
        if (progress is not { Status: OperationStatus.Queued or OperationStatus.Processing })
        {
            return false;
        }

        var cancelled = progress with
        {
            Status = OperationStatus.Cancelled,
            CompletedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Cancelled"
        };
        return await ProgressStore.TrySetUnlessEndedAsync(cancelled, _cancelledProgressLifetime, cancellationToken)
            .ConfigureAwait(false);
    }

    // Runs beside the upload and ends with it.
    protected async Task CancelWhenRequestedElsewhereAsync(string uploadId, CancellationTokenSource cancellation)
    {
        var trackedSince = DateTimeOffset.UtcNow;
        using var timer = new PeriodicTimer(_cancellationPollInterval);
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false) && IsTracked(uploadId, cancellation))
        {
            try
            {
                // Progress with an earlier start belongs to a previous upload that used the same id.
                var progress = await ProgressStore.GetProgressAsync(uploadId).ConfigureAwait(false);
                if (progress is { Status: OperationStatus.Cancelled } && progress.StartedAt >= trackedSince
                    && IsTracked(uploadId, cancellation))
                {
                    await cancellation.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
            // The upload can finish, and dispose its source, between the check and the cancellation.
            catch (ObjectDisposedException)
            {
                return;
            }
            // A store failure must not end the upload; the next tick reads the progress again.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                FileStorageLog.CancellationReadFailed(Logger, ex, uploadId);
            }
        }
    }

    private bool IsTracked(string uploadId, CancellationTokenSource cancellation)
        => UploadCancellationTokens.TryGetValue(uploadId, out var current) && ReferenceEquals(current, cancellation);
}
