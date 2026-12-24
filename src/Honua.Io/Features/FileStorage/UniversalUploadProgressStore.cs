// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.FileStorage;

internal sealed class UniversalUploadProgressStore : IUploadProgressStore
{
    private const int MaxCompareAndSetAttempts = 3;

    private readonly IUniversalProgressStore _progressStore;

    public UniversalUploadProgressStore(IUniversalProgressStore progressStore)
    {
        _progressStore = progressStore ?? throw new ArgumentNullException(nameof(progressStore));
    }

    public Task SetProgressAsync(
        string uploadId,
        UploadProgress progress,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);
        ArgumentNullException.ThrowIfNull(progress);
        return _progressStore.SetProgressAsync(uploadId, progress, ttl, cancellationToken);
    }

    public async Task<bool> TrySetUnlessEndedAsync(UploadProgress progress, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var write = new OperationProgressWrite(progress.UploadId, progress, ttl);
        var observedStatus = OperationStatus.Processing;
        for (var attempt = 0; attempt < MaxCompareAndSetAttempts; attempt++)
        {
            var result = await _progressStore.TrySetProgressAsync(write, observedStatus, cancellationToken).ConfigureAwait(false);
            if (result.Outcome == ProgressCompareAndSetOutcome.NotFound)
            {
                await _progressStore.SetProgressAsync(progress.UploadId, progress, ttl, cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (result is not { Outcome: ProgressCompareAndSetOutcome.StatusMismatch, CurrentProgress.Status: OperationStatus.Queued or OperationStatus.Processing })
            {
                return result.Outcome == ProgressCompareAndSetOutcome.Updated;
            }

            observedStatus = result.CurrentProgress.Status;
        }

        return false;
    }

    public Task<UploadProgress?> GetProgressAsync(string uploadId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);
        return _progressStore.GetProgressAsync<UploadProgress>(uploadId, cancellationToken);
    }

    public Task DeleteProgressAsync(string uploadId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);
        return _progressStore.DeleteProgressAsync(uploadId, cancellationToken);
    }

    public Task<IReadOnlyList<string>> GetActiveUploadIdsAsync(CancellationToken cancellationToken = default)
    {
        return _progressStore.GetActiveOperationIdsAsync(OperationType.Upload, cancellationToken);
    }

    public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default)
    {
        return _progressStore.GetActiveOperationsAsync<UploadProgress>(OperationType.Upload, cancellationToken);
    }
}
