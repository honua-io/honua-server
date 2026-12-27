// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class JobExecutionService
{
    private async Task RecordFailedAttemptAsync(ExecutionJobRecord failedAttempt, AttemptEnd end, int maxAttempts)
    {
        if (logStore is null)
        {
            return;
        }

        var attempt = Math.Max(1, failedAttempt.AttemptCount);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["attempt"] = attempt.ToString(CultureInfo.InvariantCulture),
            ["attempt.max"] = maxAttempts.ToString(CultureInfo.InvariantCulture),
            ["failure.reason"] = end.Reason,
        };
        if (!string.IsNullOrWhiteSpace(end.Code))
        {
            metadata["error.code"] = end.Code;
        }

        var codeSuffix = string.IsNullOrWhiteSpace(end.Code) ? string.Empty : $" (error code: {end.Code})";
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Attempt {attempt} of {maxAttempts} failed: {end.Reason}{codeSuffix}");
        try
        {
            await logStore.AppendAsync(failedAttempt.OperationId, new ExecutionLogEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Level = ExecutionLogLevel.Warning,
                Message = message,
                Phase = "attempt-failed",
                Metadata = metadata
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.FailedAttemptLogFailed(logger, failedAttempt.OperationId, ex);
        }
    }
}
