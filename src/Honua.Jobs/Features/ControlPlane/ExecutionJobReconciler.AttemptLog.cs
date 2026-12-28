// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class ExecutionJobReconciler
{
    private sealed class FailedAttemptInfo
    {
        public string? Reason { get; init; }

        public string? ErrorCode { get; init; }

        public FailedAttemptInfo(string? reason, string? errorCode)
        {
            Reason = reason;
            ErrorCode = errorCode;
        }
    }

    private async Task<(bool PersistedSuccess, string Outcome)> PersistReconciledUpdateAsync(
        ExecutionJobRecord previous,
        ExecutionJobRecord updated,
        CancellationToken cancellationToken)
    {
        var failedAttempt = IsRetryTransition(previous, updated)
            ? new FailedAttemptInfo(updated.ErrorMessage, updated.ErrorCode)
            : null;
        var toPersist = failedAttempt is null
            ? updated
            : updated with { ErrorMessage = null, ErrorCode = null, RasterExecutionJson = null };
        var persisted = await jobStore.TrySetAsync(toPersist, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!persisted)
        {
            Log.ExecutionJobCasConflict(logger, previous.OperationId);
            return (false, "cas_conflict");
        }

        ControlPlaneTelemetry.RecordExecutionTransition(previous, toPersist);
        RasterBatchSummaryMerger.RecordCommittedObservation(previous, updated);
        if (failedAttempt is not null)
        {
            await RecordFailedRemoteAttemptAsync(previous, failedAttempt).ConfigureAwait(false);
        }

        await BridgeProgressAsync(previous, toPersist, cancellationToken).ConfigureAwait(false);
        if (toPersist.Status.IsTerminal())
        {
            await NotifyTerminalAsync(toPersist).ConfigureAwait(false);
        }

        Log.ExecutionJobReconciled(logger, previous.OperationId, toPersist.Status.ToString(), toPersist.PercentComplete ?? double.NaN);
        return (toPersist.Status == ExecutionJobStatus.Succeeded, "changed");
    }

    private static bool IsRetryTransition(ExecutionJobRecord previous, ExecutionJobRecord updated)
        => previous.Status is ExecutionJobStatus.Provisioning or ExecutionJobStatus.Running
            && updated.Status == ExecutionJobStatus.Queued
            && updated.CurrentPhase is not null
            && updated.CurrentPhase.StartsWith("Retrying (attempt ", StringComparison.Ordinal);

    private async Task RecordFailedRemoteAttemptAsync(ExecutionJobRecord previous, FailedAttemptInfo failure)
    {
        if (LogStore is null)
        {
            return;
        }

        var entry = BuildFailedAttemptEntry(previous, failure);
        try
        {
            await LogStore.AppendAsync(previous.OperationId, entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ExecutionJobProgressBridgeFailed(logger, previous.OperationId, ex);
        }
    }

    private static ExecutionLogEntry BuildFailedAttemptEntry(ExecutionJobRecord previous, FailedAttemptInfo failure)
    {
        var attempt = Math.Max(1, previous.AttemptCount);
        var maxAttempts = (previous.RetryPolicy ?? JobRetryPolicy.Default).MaxAttempts;
        var reason = string.IsNullOrWhiteSpace(failure.Reason) ? "Remote attempt failed." : failure.Reason;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["attempt"] = attempt.ToString(CultureInfo.InvariantCulture),
            ["attempt.max"] = maxAttempts.ToString(CultureInfo.InvariantCulture),
            ["failure.reason"] = reason,
        };
        if (!string.IsNullOrWhiteSpace(failure.ErrorCode))
        {
            metadata["error.code"] = failure.ErrorCode;
        }

        var codeSuffix = string.IsNullOrWhiteSpace(failure.ErrorCode) ? string.Empty : $" (error code: {failure.ErrorCode})";
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Attempt {attempt} of {maxAttempts} failed: {reason}{codeSuffix}");
        return new ExecutionLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Level = ExecutionLogLevel.Warning,
            Message = message,
            Phase = "attempt-failed",
            Metadata = metadata
        };
    }
}
