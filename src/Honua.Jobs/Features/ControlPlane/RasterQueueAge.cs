// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.ServiceDefaults;

namespace Honua.ControlPlane;

// How long the oldest job has waited for a native raster worker, by where it would run.
internal static class RasterQueueAge
{
    private static volatile IReadOnlyDictionary<RasterExecutionPlacement, double> _latest = OldestWaitSeconds([], default);

    // Kept as a field so the observable gauge stays registered for the meter's lifetime.
    public static readonly ObservableGauge<double> Gauge = HonuaTelemetry.Meter.CreateObservableGauge(
        RasterExecutionTelemetry.Metrics.QueueAge,
        Observe,
        unit: null,
        "Seconds the oldest waiting raster job has been ready to run; zero when none waits.");

    public static void Update(IReadOnlyList<ExecutionJobRecord> activeJobs, DateTimeOffset now)
        => _latest = OldestWaitSeconds(activeJobs, now);

    // An empty queue reports zero, so that a missing series always means missing telemetry.
    public static IReadOnlyDictionary<RasterExecutionPlacement, double> OldestWaitSeconds(
        IReadOnlyList<ExecutionJobRecord> activeJobs, DateTimeOffset now)
    {
        var oldest = new Dictionary<RasterExecutionPlacement, double>
        {
            [RasterExecutionPlacement.Local] = 0,
            [RasterExecutionPlacement.Batch] = 0,
        };
        foreach (var job in activeJobs.Where(IsWaitingForRasterWorker))
        {
            var placement = PlacementOf(job);
            oldest[placement] = Math.Max(oldest[placement], (now - ReadySince(job)).TotalSeconds);
        }

        return oldest;
    }

    private static bool IsWaitingForRasterWorker(ExecutionJobRecord job)
        => job is { Status: ExecutionJobStatus.Queued, Spec.Kind: ExecutionJobKind.Geoprocessing }
            && RuntimeProfiles.Normalize(job.Spec.RuntimeProfile) == RuntimeProfiles.Native;

    private static RasterExecutionPlacement PlacementOf(ExecutionJobRecord job)
        => job.Spec.TargetKind == BatchComputeTargetKind.AwsBatch
            ? RasterExecutionPlacement.Batch
            : RasterExecutionPlacement.Local;

    // A later wait starts at the transition that queued the job again, which may set no retry time.
    private static DateTimeOffset ReadySince(ExecutionJobRecord job)
        => job.NextRetryAt ?? (IsFirstWait(job) ? job.CreatedAt : job.UpdatedAt);

    // A Batch attempt is counted when it is submitted, so its first wait already has one attempt.
    private static bool IsFirstWait(ExecutionJobRecord job)
        => job.ManualRetryGeneration == 0
            && job.AttemptCount <= (PlacementOf(job) == RasterExecutionPlacement.Batch ? 1 : 0);

    private static IEnumerable<Measurement<double>> Observe()
        => _latest.Select(age => new Measurement<double>(
            age.Value,
            RasterExecutionTelemetry.CreateQueueAgeMetricTags(
                age.Key,
                age.Key == RasterExecutionPlacement.Batch
                    ? RasterTelemetryBackendFamily.AwsBatch
                    : RasterTelemetryBackendFamily.LocalNative)));
}
