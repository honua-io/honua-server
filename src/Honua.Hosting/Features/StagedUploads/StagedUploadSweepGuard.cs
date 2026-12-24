// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.StagedUploads;

internal readonly record struct StagedUploadSweepItem(StagedUploadCleanupKind Kind, Guid SessionId);

// One session's failure never stops a sweep: its row keeps the work for the next sweep, and the rest go on.
internal sealed partial class StagedUploadSweepGuard(ILogger logger)
{
    public async Task RunAsync(StagedUploadSweepItem item, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work().ConfigureAwait(false);
            StagedUploadMetrics.RecordCleaned(item.Kind);
        }
        catch (Exception exception) when (IsSessionFailure(exception, cancellationToken))
        {
            StagedUploadMetrics.RecordCleanupFailed(item.Kind);
            // The content store has already logged an unavailable store.
            if (exception is not StagedUploadException { Failure: StagedUploadFailure.StorageUnavailable })
            {
                SessionSweepFailed(logger, item.SessionId, exception.GetType().Name);
            }
        }
    }

    private static bool IsSessionFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not OutOfMemoryException
           && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    [LoggerMessage(EventId = 5652, Level = LogLevel.Warning,
        Message = "Staged upload cleanup for session {SessionId} failed with {FailureType}; the next sweep retries it.")]
    private static partial void SessionSweepFailed(ILogger logger, Guid sessionId, string failureType);
}
