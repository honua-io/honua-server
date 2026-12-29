// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.FileStorage;

// Only the server instance that receives an upload can stop it. Any other instance marks the shared progress as
// cancelled, which the receiving instance reads while the upload runs.
internal abstract partial class CloudFileStorageBase
{
    private static readonly TimeSpan _cancellationPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _cancelledProgressLifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Action> _uploadPollStops = new(StringComparer.Ordinal);

    protected void RegisterUploadCancellation(string uploadId, CancellationTokenSource cancellation)
    {
        CancellationTokenSource? prior = null;
        UploadCancellationTokens.AddOrUpdate(
            uploadId,
            cancellation,
            (_, existing) =>
            {
                prior = existing;
                return cancellation;
            });

        if (prior is not null && !ReferenceEquals(prior, cancellation))
        {
            StopUploadPoll(uploadId);
            TryCancelSynchronously(prior);
        }

        _ = CancelWhenRequestedElsewhereAsync(uploadId, cancellation);
    }

    protected void UnregisterUploadCancellation(string uploadId, CancellationTokenSource cancellation)
    {
        UploadCancellationTokens.TryRemove(new KeyValuePair<string, CancellationTokenSource>(uploadId, cancellation));
        StopUploadPoll(uploadId);
    }

    private void StopUploadPoll(string uploadId)
    {
        if (_uploadPollStops.TryRemove(uploadId, out var cancelPoll))
        {
            cancelPoll();
        }
    }

    private static void TryCancelSynchronously(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The source was already disposed by a concurrent upload completion.
        }
    }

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
    private async Task CancelWhenRequestedElsewhereAsync(
        string uploadId,
        CancellationTokenSource cancellation)
    {
        var trackedSince = DateTimeOffset.UtcNow;
        using var pollStop = CreatePollStopSource(cancellation);
        if (pollStop is null)
        {
            return;
        }

        Action cancelPoll = () => TryCancelSynchronously(pollStop);
        _uploadPollStops[uploadId] = cancelPoll;
        var pollToken = pollStop.Token;
        try
        {
            if (!IsTracked(uploadId, cancellation))
            {
                return;
            }

            using var timer = new PeriodicTimer(_cancellationPollInterval);
            while (await timer.WaitForNextTickAsync(pollToken).ConfigureAwait(false) && IsTracked(uploadId, cancellation))
            {
                if (await TryCancelFromSharedProgressAsync(uploadId, cancellation, trackedSince).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (pollToken.IsCancellationRequested)
        {
            // Upload completed or was cancelled locally.
        }
        finally
        {
            _uploadPollStops.TryRemove(new KeyValuePair<string, Action>(uploadId, cancelPoll));
        }
    }

    private static CancellationTokenSource? CreatePollStopSource(CancellationTokenSource cancellation)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        }
        catch (ObjectDisposedException)
        {
            // The upload finished and disposed its source before polling started.
            return null;
        }
    }

    private async Task<bool> TryCancelFromSharedProgressAsync(
        string uploadId,
        CancellationTokenSource cancellation,
        DateTimeOffset trackedSince)
    {
        try
        {
            // Progress with an earlier start belongs to a previous upload that used the same id.
            var progress = await ProgressStore.GetProgressAsync(uploadId).ConfigureAwait(false);
            if (progress is { Status: OperationStatus.Cancelled } && progress.StartedAt >= trackedSince
                && IsTracked(uploadId, cancellation))
            {
                await cancellation.CancelAsync().ConfigureAwait(false);
                return true;
            }
        }
        // The upload can finish, and dispose its source, between the check and the cancellation.
        catch (ObjectDisposedException)
        {
            return true;
        }
        // A store failure must not end the upload; the next tick reads the progress again.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FileStorageLog.CancellationReadFailed(Logger, ex, uploadId);
        }

        return false;
    }

    private bool IsTracked(string uploadId, CancellationTokenSource cancellation)
        => UploadCancellationTokens.TryGetValue(uploadId, out var current) && ReferenceEquals(current, cancellation);
}
