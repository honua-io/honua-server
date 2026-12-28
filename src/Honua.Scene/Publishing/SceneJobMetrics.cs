// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Honua.Core.Features.Scene.Domain;
using Honua.ServiceDefaults;

namespace Honua.Infrastructure.Scene;

internal enum SceneValidationOutcome
{
    Valid,
    Invalid,
}

// Every label value comes from a closed enum, so scene, file and user names cannot reach a series.
internal static class SceneJobMetrics
{
    private const string SourceKindLabel = "source_kind";
    private const string OutcomeLabel = "outcome";
    private const string LimitLabel = "limit";
    private const string StateLabel = "state";

    private static SceneUsage? _latestUsage;

    // A declared unit would be appended to the exported series name, so units live in the names.
    private static readonly Counter<long> LimitRejections = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_limit_rejections_total",
        unit: null,
        "Scene requests and jobs refused or stopped by a limit.");

    private static readonly Counter<long> JobsFinished = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_jobs_finished_total",
        unit: null,
        "Admitted scene jobs by final outcome.");

    private static readonly Histogram<double> JobDurationMs = HonuaTelemetry.Meter.CreateHistogram<double>(
        "honua_scene_job_duration_ms",
        unit: null,
        "Wall-clock run time of scene jobs in milliseconds, excluding queue time.");

    private static readonly Histogram<long> JobStagedBytes = HonuaTelemetry.Meter.CreateHistogram<long>(
        "honua_scene_job_staged_bytes",
        unit: null,
        "Size in bytes of the finished output tree a scene job staged, not its peak scratch use.");

    private static readonly Histogram<long> JobPeakScratchBytes = HonuaTelemetry.Meter.CreateHistogram<long>(
        "honua_scene_job_peak_scratch_bytes",
        unit: null,
        "Peak staging and scratch directory size in bytes observed during a scene publish or import job.");

    private static readonly Counter<long> ValidationCount = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_validation_total",
        unit: null,
        "Scene source and output validation executions by source kind and outcome.");

    private static readonly Histogram<double> ValidationDurationMs = HonuaTelemetry.Meter.CreateHistogram<double>(
        "honua_scene_validation_duration_ms",
        unit: null,
        "Wall-clock duration of scene validation work in milliseconds by source kind and outcome.");

    private static readonly Histogram<double> TilingCpuMs = HonuaTelemetry.Meter.CreateHistogram<double>(
        "honua_scene_tiling_cpu_ms",
        unit: null,
        "Process CPU time spent in scene tiling and mesh/point-cloud generation in milliseconds by source kind.");

    private static readonly Counter<long> SourceBytes = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_source_bytes_total",
        unit: null,
        "Source bytes handed to scene jobs that started.");

    private static readonly Counter<long> PublishedBytes = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_published_bytes_total",
        unit: null,
        "Output bytes of published scenes.");

    private static readonly Counter<long> PublishedObjects = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_scene_published_objects_total",
        unit: null,
        "Output files of published scenes.");

    private static readonly ObservableGauge<long> StoredBytes = HonuaTelemetry.Meter.CreateObservableGauge(
        "honua_scene_stored_bytes",
        () => ObserveUsage(total => total.Bytes),
        unit: null,
        "Stored scene bytes that count towards the deployment limit, by state.");

    private static readonly ObservableGauge<long> StoredScenes = HonuaTelemetry.Meter.CreateObservableGauge(
        "honua_scene_stored_scenes",
        () => ObserveUsage(total => total.Count),
        unit: null,
        "Scene revisions that count towards the deployment limit, by state.");

    // Null removes the stored-scene series, so a failed read shows as a gap and not as an old value.
    public static void ReportUsage(SceneUsage? usage) => Volatile.Write(ref _latestUsage, usage);

    public static void RecordRejection(SceneSourceKind sourceKind, SceneLimit limit)
        => LimitRejections.Add(1, new TagList
        {
            { SourceKindLabel, sourceKind.ToWireValue() },
            { LimitLabel, limit.ToWireValue() },
        });

    public static void RecordStarted(SceneSourceKind sourceKind, long sourceBytes)
        => SourceBytes.Add(sourceBytes, SourceKindTag(sourceKind));

    public static void RecordStaged(SceneSourceKind sourceKind, SceneOutputSize output)
        => JobStagedBytes.Record(output.Bytes, SourceKindTag(sourceKind));

    public static void RecordPeakScratch(SceneSourceKind sourceKind, long peakBytes)
    {
        if (peakBytes < 0)
        {
            return;
        }

        JobPeakScratchBytes.Record(peakBytes, SourceKindTag(sourceKind));
    }

    public static void RecordValidation(SceneSourceKind sourceKind, SceneValidationOutcome outcome, TimeSpan duration)
    {
        var tags = new TagList
        {
            { SourceKindLabel, sourceKind.ToWireValue() },
            { OutcomeLabel, ToWireValue(outcome) },
        };
        ValidationCount.Add(1, tags);
        ValidationDurationMs.Record(Math.Max(0.0, duration.TotalMilliseconds), tags);
    }

    public static void RecordTilingCpu(SceneSourceKind sourceKind, double cpuMilliseconds)
        => TilingCpuMs.Record(Math.Max(0.0, cpuMilliseconds), SourceKindTag(sourceKind));

    internal static string ToWireValue(SceneValidationOutcome outcome) => outcome switch
    {
        SceneValidationOutcome.Valid => "valid",
        SceneValidationOutcome.Invalid => "invalid",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown scene validation outcome."),
    };

    public static void RecordPublished(SceneSourceKind sourceKind, SceneOutputSize output)
    {
        PublishedBytes.Add(output.Bytes, SourceKindTag(sourceKind));
        PublishedObjects.Add(output.Objects, SourceKindTag(sourceKind));
    }

    public static void RecordFinished(SceneSourceKind sourceKind, SceneJobOutcome outcome, TimeSpan? runTime)
    {
        var tags = new TagList
        {
            { SourceKindLabel, sourceKind.ToWireValue() },
            { OutcomeLabel, outcome.ToWireValue() },
        };
        JobsFinished.Add(1, tags);
        if (runTime is { } elapsed)
        {
            JobDurationMs.Record(elapsed.TotalMilliseconds, tags);
        }
    }

    private static Measurement<long>[] ObserveUsage(Func<SceneUsageTotal, long> select)
    {
        return Volatile.Read(ref _latestUsage) is { } usage
            ?
            [
                Measure("active", usage.Active),
                Measure("superseded", usage.Superseded),
                Measure("abandoned", usage.Abandoned),
                Measure("in_flight", new SceneUsageTotal(usage.InFlightSources.Count, usage.InFlightOutputBytes)),
            ]
            : [];

        Measurement<long> Measure(string state, SceneUsageTotal total)
            => new(select(total), new KeyValuePair<string, object?>(StateLabel, state));
    }

    private static KeyValuePair<string, object?> SourceKindTag(SceneSourceKind sourceKind)
        => new(SourceKindLabel, sourceKind.ToWireValue());
}
