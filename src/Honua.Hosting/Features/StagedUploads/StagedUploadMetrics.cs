// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.ServiceDefaults;

namespace Honua.Infrastructure.StagedUploads;

internal enum StagedUploadOutcome { Published, Rejected, Failed }

internal enum StagedUploadCleanupKind { ClosedSession, SupersededParts, Tombstone, OrphanFolder }

// Every label value comes from a closed enum, so file, session and user names cannot reach a series.
internal static class StagedUploadMetrics
{
    private const string OutcomeLabel = "outcome";
    private const string KindLabel = "kind";
    private const string LimitLabel = "limit";

    // Negative while no sweep has measured it, so a failed sweep shows as a gap and not as an old value.
    private const double UnknownAge = -1;

    private static double _oldestOrphanAgeSeconds = UnknownAge;

    // From a small file in 50 ms to a file of many gigabytes in an hour.
    private static readonly double[] CompletionBucketBoundaries =
        [50, 100, 250, 500, 1_000, 2_500, 5_000, 10_000, 30_000, 60_000, 120_000, 300_000, 600_000, 1_800_000, 3_600_000];

    // A declared unit would be appended to the exported series name, so units live in the names.
    private static readonly Counter<long> AcceptedBytes = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_staged_upload_accepted_bytes_total",
        unit: null,
        "Bytes of upload parts stored for the first time.");

    private static readonly Counter<long> RetriedBytes = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_staged_upload_retried_bytes_total",
        unit: null,
        "Bytes of upload parts sent again after they were stored, or received and then discarded.");

    private static readonly Counter<long> LimitRejections = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_staged_upload_limit_rejections_total",
        unit: null,
        "Upload sessions refused by a limit, before any byte was accepted.");

    private static readonly Histogram<double> CompletionDurationMs = HonuaTelemetry.Meter.CreateHistogram<double>(
        "honua_staged_upload_completion_duration_ms",
        unit: null,
        "Time in milliseconds to join, verify and publish an upload, by outcome.",
        tags: null,
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = CompletionBucketBoundaries });

    private static readonly Counter<long> Cleanups = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_staged_upload_cleanups_total",
        unit: null,
        "Cleanups of stored upload files, by kind and outcome.");

    private static readonly ObservableGauge<double> OldestOrphanAgeSeconds = HonuaTelemetry.Meter.CreateObservableGauge(
        "honua_staged_upload_oldest_orphan_age_seconds",
        ObserveOldestOrphanAge,
        unit: null,
        "Age in seconds of the oldest upload files still waiting to be removed; zero when none wait.");

    public static void RecordAccepted(long bytes) => AcceptedBytes.Add(bytes);

    public static void RecordRetried(long bytes) => RetriedBytes.Add(bytes);

    public static void RecordLimitRejection(StagedUploadFailure limit)
        => LimitRejections.Add(1, new KeyValuePair<string, object?>(
            LimitLabel, limit == StagedUploadFailure.SessionLimitReached ? "open_sessions" : "staged_bytes"));

    public static void RecordCompletion(TimeSpan elapsed, StagedUploadOutcome outcome)
        => CompletionDurationMs.Record(
            elapsed.TotalMilliseconds, new KeyValuePair<string, object?>(OutcomeLabel, ToLabel(outcome)));

    public static void RecordCleaned(StagedUploadCleanupKind kind) => RecordCleanup(kind, "removed");

    public static void RecordCleanupFailed(StagedUploadCleanupKind kind) => RecordCleanup(kind, "failed");

    public static void ReportOldestOrphanAge(TimeSpan? age)
        => Volatile.Write(ref _oldestOrphanAgeSeconds, age?.TotalSeconds ?? UnknownAge);

    private static void RecordCleanup(StagedUploadCleanupKind kind, string outcome)
        => Cleanups.Add(1, new TagList { { KindLabel, ToLabel(kind) }, { OutcomeLabel, outcome } });

    private static IEnumerable<Measurement<double>> ObserveOldestOrphanAge()
        => Volatile.Read(ref _oldestOrphanAgeSeconds) is var age and not UnknownAge ? [new Measurement<double>(age)] : [];

    private static string ToLabel(StagedUploadOutcome outcome) => outcome switch
    {
        StagedUploadOutcome.Published => "published",
        StagedUploadOutcome.Rejected => "rejected",
        StagedUploadOutcome.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown upload outcome."),
    };

    private static string ToLabel(StagedUploadCleanupKind kind) => kind switch
    {
        StagedUploadCleanupKind.ClosedSession => "closed_session",
        StagedUploadCleanupKind.SupersededParts => "superseded_parts",
        StagedUploadCleanupKind.Tombstone => "tombstone",
        StagedUploadCleanupKind.OrphanFolder => "orphan_folder",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown cleanup kind."),
    };
}
