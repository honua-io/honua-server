// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Edit;

// Reads back rows an edit has already committed. The commit is the outcome: a cancelled,
// denied or failed readback yields the fallback so the caller still acknowledges the write.
public static partial class CommittedEditReadback
{
    public static async Task<T> ReadOrFallbackAsync<T>(
        Func<Task<T>> read,
        T fallback,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(logger);
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is not OperationCanceledException)
            {
                RecordReadbackFailure(ex, logger);
            }

            return fallback;
        }
    }

    private static void RecordReadbackFailure(Exception exception, ILogger logger)
    {
        if (Activity.Current is { } activity)
        {
            activity.SetTag("honua.edit.readback_failed", true);
            activity.SetTag("exception.type", exception.GetType().FullName);
        }

        LogReadbackFallback(logger, exception);
    }

    [LoggerMessage(
        EventId = 7634,
        Level = LogLevel.Warning,
        Message = "Post-commit edit readback failed; returning fallback response")]
    private static partial void LogReadbackFallback(ILogger logger, Exception exception);
}
