// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;

namespace Honua.Core.Features.Geoprocessing.Raster;

// Every instrument leaves its unit unset: the exporter would otherwise rename the series that the
// dashboards and alerts query.
public static class RasterExecutionMetrics
{
    public const string MeterName = "Honua.Worker.Gdal.RasterExecution";

    private const long Mebibyte = 1024 * 1024;

    private static readonly Meter RasterMeter = new(MeterName);

    private static readonly InstrumentAdvice<double> PhaseSeconds = new()
    {
        HistogramBucketBoundaries = [0.1, 0.5, 1, 5, 15, 30, 60, 120, 300, 600, 1800, 3600, 7200, 21600],
    };

    private static readonly InstrumentAdvice<long> ByteSizes = new()
    {
        HistogramBucketBoundaries =
        [
            Mebibyte, 4 * Mebibyte, 16 * Mebibyte, 64 * Mebibyte, 256 * Mebibyte, 1024 * Mebibyte,
            4096 * Mebibyte, 16384 * Mebibyte, 65536 * Mebibyte, 262144 * Mebibyte,
        ],
    };

    private static readonly Histogram<double> PhaseDuration = RasterMeter.CreateHistogram(
        RasterExecutionTelemetry.Metrics.PhaseDuration, unit: null, "Seconds spent in each raster execution phase.", tags: null, PhaseSeconds);

    private static readonly Counter<long> AdmissionRejections = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.AdmissionRejections, unit: null, "Raster executions refused before any work.");

    private static readonly Counter<long> Failures = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.Failures, unit: null, "Failed raster executions by what ended them.");

    private static readonly Counter<long> EstimatedCells = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.EstimatedCells, unit: null, "Input grid cells expected before the run.");

    private static readonly Counter<long> ActualCells = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.ActualCells, unit: null, "Input grid cells of the rasters that were opened.");

    private static readonly Counter<long> EstimatedBytes = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.EstimatedBytes, unit: null, "Decoded input bytes expected before the run.");

    private static readonly Counter<long> ActualBytes = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.ActualBytes, unit: null, "Decoded input bytes of the rasters that were opened.");

    private static readonly Counter<long> ArtifactIoBytes = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.ArtifactIoBytes, unit: null, "Bytes moved to and from the artifact store.");

    private static readonly Counter<long> ArtifactIoRequests = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.ArtifactIoRequests, unit: null, "Artifact store operations.");

    private static readonly Histogram<double> ArtifactIoDuration = RasterMeter.CreateHistogram(
        RasterExecutionTelemetry.Metrics.ArtifactIoDuration, unit: null, "Seconds one execution spent on artifact store operations.", tags: null, PhaseSeconds);

    private static readonly Histogram<long> ArtifactSize = RasterMeter.CreateHistogram(
        RasterExecutionTelemetry.Metrics.ArtifactSizeBytes, unit: null, "Output bytes published by one execution.", tags: null, ByteSizes);

    private static readonly Counter<long> CacheOperations = RasterMeter.CreateCounter<long>(
        RasterExecutionTelemetry.Metrics.CacheOperations, unit: null, "Artifact reads by cache result.");

    private static readonly Histogram<long> PeakRss = RasterMeter.CreateHistogram(
        RasterExecutionTelemetry.Metrics.WorkerPeakRss, unit: null, "Peak resident bytes of the largest native tool process.", tags: null, ByteSizes);

    private static readonly Histogram<long> PeakScratch = RasterMeter.CreateHistogram(
        RasterExecutionTelemetry.Metrics.WorkerPeakScratch, unit: null, "Peak scratch bytes of one execution.", tags: null, ByteSizes);

    // A counter that first appears at one has no earlier sample, so increase() would miss the first
    // failure of a class.
    public static void PublishZeroCounts(RasterExecutionPlacement placement)
    {
        foreach (var failureClass in Enum.GetValues<RasterTelemetryFailureClass>())
        {
            Failures.Add(0, RasterExecutionTelemetry.CreateFailureMetricTags(placement, failureClass));
        }
    }

    public static void Record(RasterExecutionTelemetrySummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        if (summary.Outcome == RasterTelemetryOutcome.Refused)
        {
            AdmissionRejections.Add(1, RasterExecutionTelemetry.CreateAdmissionMetricTags(
                summary.Placement, summary.Admission, summary.Outcome));
        }

        if (summary.FailureClass is { } failureClass)
        {
            Failures.Add(1, RasterExecutionTelemetry.CreateFailureMetricTags(summary.Placement, failureClass));
        }

        RecordPhases(summary);
        RecordWork(summary);
        RecordArtifactIo(summary);
        RecordResources(summary);
    }

    private static void RecordPhases(RasterExecutionTelemetrySummary summary)
    {
        RecordPhase(RasterTelemetryPhase.Queue, summary.Actual.QueueSeconds);
        RecordPhase(RasterTelemetryPhase.Start, summary.Actual.StartSeconds);
        RecordPhase(RasterTelemetryPhase.Run, summary.Actual.RunSeconds);
        RecordPhase(RasterTelemetryPhase.Publish, summary.Actual.PublicationSeconds);
        RecordPhase(RasterTelemetryPhase.Register, summary.Actual.RegistrationSeconds);

        void RecordPhase(RasterTelemetryPhase phase, double? seconds)
        {
            if (seconds is { } observed)
            {
                PhaseDuration.Record(observed, RasterExecutionTelemetry.CreateLifecycleMetricTags(
                    summary.Placement, phase, summary.Outcome));
            }
        }
    }

    private static void RecordWork(RasterExecutionTelemetrySummary summary)
    {
        var tags = RasterExecutionTelemetry.CreateEstimateMetricTags(summary.Placement, summary.BackendFamily);
        EstimatedCells.Add(CountableEstimate(summary.Estimate.InputCells), tags);
        ActualCells.Add(summary.Actual.InputCells ?? 0, tags);
        EstimatedBytes.Add(CountableEstimate(summary.Estimate.DecodedBytes), tags);
        ActualBytes.Add(summary.Actual.DecodedBytes ?? 0, tags);
    }

    // The submitter declares the grid. An absurd one would overflow the running total for good.
    private static long CountableEstimate(long? estimate)
    {
        const long largestPlausible = 1L << 50;
        return estimate is >= 0 and <= largestPlausible ? estimate.Value : 0;
    }

    private static void RecordArtifactIo(RasterExecutionTelemetrySummary summary)
    {
        var actual = summary.Actual;
        RecordOperation(summary.Placement, new ArtifactOperationTotals(RasterTelemetryIoOperation.Read)
        {
            Requests = actual.ArtifactReadRequestCount ?? 0,
            Failures = actual.ArtifactReadFailureCount ?? 0,
            Bytes = actual.ArtifactReadBytes ?? 0,
            Seconds = actual.ArtifactReadSeconds ?? 0,
        });
        RecordOperation(summary.Placement, new ArtifactOperationTotals(RasterTelemetryIoOperation.Write)
        {
            Requests = actual.ArtifactWriteRequestCount ?? 0,
            Failures = actual.ArtifactWriteFailureCount ?? 0,
            Bytes = actual.ArtifactWriteBytes ?? 0,
            Seconds = actual.ArtifactWriteSeconds ?? 0,
        });

        RecordCacheResult(summary, RasterTelemetryCacheResult.Hit, actual.CacheHitCount);
        RecordCacheResult(summary, RasterTelemetryCacheResult.Miss, actual.CacheMissCount);
        RecordCacheResult(summary, RasterTelemetryCacheResult.Bypass, actual.CacheBypassCount);
    }

    private static void RecordOperation(RasterExecutionPlacement placement, ArtifactOperationTotals totals)
    {
        if (totals.Requests == 0)
        {
            return;
        }

        var succeeded = RasterExecutionTelemetry.CreateArtifactIoMetricTags(
            placement, totals.Operation, RasterTelemetryOutcome.Succeeded);
        var failed = RasterExecutionTelemetry.CreateArtifactIoMetricTags(
            placement, totals.Operation, RasterTelemetryOutcome.Failed);
        ArtifactIoBytes.Add(totals.Bytes, succeeded);
        ArtifactIoRequests.Add(totals.Requests - totals.Failures, succeeded);
        ArtifactIoRequests.Add(totals.Failures, failed);
        ArtifactIoDuration.Record(totals.Seconds, totals.Failures > 0 ? failed : succeeded);
    }

    private static void RecordCacheResult(
        RasterExecutionTelemetrySummary summary, RasterTelemetryCacheResult result, long? count)
    {
        if (count is > 0)
        {
            CacheOperations.Add(count.Value, RasterExecutionTelemetry.CreateCacheMetricTags(
                summary.Placement, result, summary.Outcome));
        }
    }

    private static void RecordResources(RasterExecutionTelemetrySummary summary)
    {
        var tags = RasterExecutionTelemetry.CreateWorkerResourceMetricTags(
            summary.Placement, summary.BackendFamily, summary.Outcome);
        RecordSize(ArtifactSize, summary.Actual.OutputBytes);
        RecordSize(PeakRss, summary.Actual.PeakRssBytes);
        RecordSize(PeakScratch, summary.Actual.PeakScratchBytes);

        void RecordSize(Histogram<long> histogram, long? bytes)
        {
            if (bytes is { } observed)
            {
                histogram.Record(observed, tags);
            }
        }
    }

    private sealed record ArtifactOperationTotals(RasterTelemetryIoOperation Operation)
    {
        public long Requests { get; init; }

        public long Failures { get; init; }

        public long Bytes { get; init; }

        public double Seconds { get; init; }
    }
}
