// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Honua.Core.Features.FeatureStore.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// Central telemetry for branch-versioning operations (sessions, differences, restoreRows, purgeLock).
// Uses the canonical "Honua" ActivitySource and Meter names already registered in Honua.ServiceDefaults
// so spans and Prometheus/OTLP metrics are exported without adding new source registrations.
// Metric tags are strictly low-cardinality (operation, outcome, mode); version IDs stay in spans/logs.
internal static partial class PostgresVersionManagerTelemetry
{
    internal static readonly ActivitySource ActivitySource = new("Honua", "1.0.0");

    private static readonly Meter Meter = new("Honua");

    // Counters intentionally omit OTel `unit` so Prometheus exports `honua_versioning_*_total` without
    // appending a mapped unit suffix (matches HonuaCacheMetrics).
    private static readonly Counter<long> OperationsTotal = Meter.CreateCounter<long>(
        "honua_versioning_operations_total",
        unit: null,
        "Total number of branch-versioning operations, partitioned by operation and outcome.");

    private static readonly Histogram<double> OperationDurationSeconds = Meter.CreateHistogram<double>(
        "honua_versioning_operation_duration_seconds",
        unit: "s",
        "Elapsed duration of branch-versioning operations in seconds, partitioned by operation and outcome.");

    private static readonly Counter<long> SessionsPurgedTotal = Meter.CreateCounter<long>(
        "honua_versioning_sessions_purged_total",
        unit: null,
        "Total number of durable branch-versioning sessions removed by purgeLock.");

    private static readonly Counter<long> RowsRestoredTotal = Meter.CreateCounter<long>(
        "honua_versioning_rows_restored_total",
        unit: null,
        "Total number of overlay rows restored by restoreRows.");

    private static readonly Counter<long> DifferencesReturnedTotal = Meter.CreateCounter<long>(
        "honua_versioning_differences_returned_total",
        unit: null,
        "Total number of difference features returned by differences.");

    internal static Activity? StartActivity(string name, Guid versionId, string lockScope)
    {
        var activity = ActivitySource.StartActivity(name, ActivityKind.Internal);
        activity?.SetTag("honua.version.id", versionId.ToString());
        activity?.SetTag("honua.version.service", lockScope);
        return activity;
    }

    internal readonly record struct OperationMetric
    {
        public required string Operation { get; init; }
        public required string Outcome { get; init; }
        public required TimeSpan Duration { get; init; }
        public string? Mode { get; init; }
    }

    internal readonly record struct RowsRestoredEvent
    {
        public required Guid VersionId { get; init; }
        public required int RequestedCount { get; init; }
        public required VersionRestoreRowsResult Result { get; init; }
    }

    internal static void RecordOperation(OperationMetric metric)
    {
        var seconds = Math.Max(0d, metric.Duration.TotalSeconds);
        if (metric.Mode is null)
        {
            OperationsTotal.Add(1,
                new KeyValuePair<string, object?>("operation", metric.Operation),
                new KeyValuePair<string, object?>("outcome", metric.Outcome));
            OperationDurationSeconds.Record(seconds,
                new KeyValuePair<string, object?>("operation", metric.Operation),
                new KeyValuePair<string, object?>("outcome", metric.Outcome));
            return;
        }

        OperationsTotal.Add(1,
            new KeyValuePair<string, object?>("operation", metric.Operation),
            new KeyValuePair<string, object?>("outcome", metric.Outcome),
            new KeyValuePair<string, object?>("mode", metric.Mode));
        OperationDurationSeconds.Record(seconds,
            new KeyValuePair<string, object?>("operation", metric.Operation),
            new KeyValuePair<string, object?>("outcome", metric.Outcome),
            new KeyValuePair<string, object?>("mode", metric.Mode));
    }

    internal static void RecordSessionsPurged(int count)
    {
        if (count > 0)
        {
            SessionsPurgedTotal.Add(count);
        }
    }

    internal static void RecordRowsRestored(int count)
    {
        if (count > 0)
        {
            RowsRestoredTotal.Add(count);
        }
    }

    internal static void RecordDifferencesReturned(int count)
    {
        if (count > 0)
        {
            DifferencesReturnedTotal.Add(count);
        }
    }

    internal static string ModeTag(VersionSessionMode mode) => mode == VersionSessionMode.Edit ? "edit" : "read";

    internal static void LogSessionStarted(ILogger? logger, VersionSessionMode mode, VersionSessionInfo session)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            var modeTag = ModeTag(mode);
            SessionStarted(logger, modeTag, session.VersionId, session.SessionId, session.Moment);
        }
    }

    internal static void LogSessionLocked(ILogger? logger, VersionSessionMode mode, Guid versionId)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Warning))
        {
            var modeTag = ModeTag(mode);
            SessionLocked(logger, modeTag, versionId);
        }
    }

    internal static void LogSessionRemoved(ILogger? logger, VersionSessionMode mode, Guid versionId)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            var modeTag = ModeTag(mode);
            SessionStopped(logger, modeTag, versionId, true);
        }
    }

    internal static void LogSessionStopNotFound(ILogger? logger, VersionSessionMode mode, Guid versionId)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            var modeTag = ModeTag(mode);
            SessionStopped(logger, modeTag, versionId, false);
        }
    }

    internal static void LogLockPurgedAll(ILogger? logger, Guid versionId, int purgedCount)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            LockPurged(logger, versionId, purgedCount, false);
        }
    }

    internal static void LogLockPurgedForOwner(ILogger? logger, Guid versionId, int purgedCount)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            LockPurged(logger, versionId, purgedCount, true);
        }
    }

    internal static void LogDifferencesQueried(ILogger? logger, Guid versionId, VersionDifferencesResult result)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            DifferencesQueried(
                logger,
                versionId,
                result.FromMoment,
                result.ToMoment,
                result.Differences.Length,
                result.TotalCount,
                result.ExceededTransferLimit);
        }
    }

    internal static void LogRowsRestored(ILogger? logger, RowsRestoredEvent restored)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            RowsRestored(
                logger,
                restored.VersionId,
                restored.Result.RestoredCount,
                restored.RequestedCount,
                restored.Result.BranchGeneration);
        }
    }

    internal static void LogRestoreRowsBlocked(ILogger? logger, Guid versionId, string reason)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Warning))
        {
            RestoreRowsBlocked(logger, versionId, reason);
        }
    }

    [LoggerMessage(
        EventId = 7780,
        Level = LogLevel.Information,
        Message = "Started {Mode} session {SessionId} on branch version {VersionId} at moment {Moment}")]
    private static partial void SessionStarted(ILogger logger, string mode, Guid versionId, Guid sessionId, long moment);

    [LoggerMessage(
        EventId = 7781,
        Level = LogLevel.Warning,
        Message = "Refused {Mode} session on branch version {VersionId} because a conflicting lock is active")]
    private static partial void SessionLocked(ILogger logger, string mode, Guid versionId);

    [LoggerMessage(
        EventId = 7782,
        Level = LogLevel.Information,
        Message = "Stopped {Mode} session on branch version {VersionId} (removed={Removed})")]
    private static partial void SessionStopped(ILogger logger, string mode, Guid versionId, bool removed);

    [LoggerMessage(
        EventId = 7783,
        Level = LogLevel.Information,
        Message = "Purged {PurgedCount} session lock(s) on branch version {VersionId} (ownerFiltered={OwnerFiltered})")]
    private static partial void LockPurged(ILogger logger, Guid versionId, int purgedCount, bool ownerFiltered);

    [LoggerMessage(
        EventId = 7784,
        Level = LogLevel.Information,
        Message = "Queried differences on branch version {VersionId} ({FromMoment}..{ToMoment}): returned={ReturnedCount}, total={TotalCount}, exceeded={ExceededTransferLimit}")]
    private static partial void DifferencesQueried(
        ILogger logger,
        Guid versionId,
        long fromMoment,
        long toMoment,
        int returnedCount,
        int totalCount,
        bool exceededTransferLimit);

    [LoggerMessage(
        EventId = 7785,
        Level = LogLevel.Information,
        Message = "Restored {RestoredCount} of {RequestedCount} row(s) on branch version {VersionId} at branch generation {BranchGeneration}")]
    private static partial void RowsRestored(
        ILogger logger,
        Guid versionId,
        int restoredCount,
        int requestedCount,
        long branchGeneration);

    [LoggerMessage(
        EventId = 7786,
        Level = LogLevel.Warning,
        Message = "Refused restoreRows on branch version {VersionId}: {Reason}")]
    private static partial void RestoreRowsBlocked(ILogger logger, Guid versionId, string reason);
}
