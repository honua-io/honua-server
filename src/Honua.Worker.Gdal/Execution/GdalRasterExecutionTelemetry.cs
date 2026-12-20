// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

internal sealed record DispatchTelemetryObservation
{
    public required long StartTimestamp { get; init; }

    public required int HydratedSourceCount { get; init; }

    public required RasterTelemetryAdmissionClass Admission { get; init; }

    public required RasterTelemetryOutcome Outcome { get; init; }

    public required string ReasonCode { get; init; }
}

internal static class GdalRasterExecutionTelemetry
{
    public const string LogMetadataKey = "honua.raster.telemetry";

    private const string AwsBatchJobIdEnvVar = "AWS_BATCH_JOB_ID";
    private const string UnknownWorkerVersion = "unknown";

    public static RasterExecutionPlacement ResolvePlacement()
        => ResolvePlacement(Environment.GetEnvironmentVariable(AwsBatchJobIdEnvVar));

    internal static RasterExecutionPlacement ResolvePlacement(string? awsBatchJobId)
        => string.IsNullOrWhiteSpace(awsBatchJobId)
            ? RasterExecutionPlacement.Local
            : RasterExecutionPlacement.Batch;

    public static string ResolveWorkerVersion()
        => typeof(GdalRasterExecutionTelemetry).Assembly.GetName().Version?.ToString()
            ?? UnknownWorkerVersion;

    public static RasterExecutionTelemetrySummary BuildSummary(DispatchTelemetryObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        var placement = ResolvePlacement();
        var backendFamily = placement == RasterExecutionPlacement.Batch
            ? RasterTelemetryBackendFamily.AwsBatch
            : RasterTelemetryBackendFamily.LocalNative;
        var residencies = observation.HydratedSourceCount > 0
            ? new[] { RasterInputResidency.StagedArtifact }
            : new[] { RasterInputResidency.Unknown };

        return new RasterExecutionTelemetrySummary
        {
            Placement = placement,
            BackendFamily = backendFamily,
            WorkerVersion = ResolveWorkerVersion(),
            InputResidencies = residencies,
            Admission = observation.Admission,
            Outcome = observation.Outcome,
            ReasonCode = observation.ReasonCode,
            Estimate = new RasterExecutionEstimateSummary
            {
                SourceCount = observation.HydratedSourceCount,
                BandCount = 0,
                ZoneCount = 0,
                InputCells = 0,
                OutputCells = 0,
                DecodedBytes = 0,
                ExpectedScratchBytes = 0,
                UsesConservativeValues = true,
            },
            Actual = new RasterExecutionActualSummary
            {
                RunSeconds = Math.Max(0.0, Stopwatch.GetElapsedTime(observation.StartTimestamp).TotalSeconds),
            },
        };
    }

    public static Task EmitAsync(
        IJobExecutionContext context,
        DispatchTelemetryObservation observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(observation);

        var summary = BuildSummary(observation);
        var json = RasterExecutionTelemetryJson.Serialize(summary);
        var level = summary.Outcome == RasterTelemetryOutcome.Succeeded
            ? ExecutionLogLevel.Info
            : ExecutionLogLevel.Warning;
        var entry = new ExecutionLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Level = level,
            Phase = RasterExecutionTelemetry.Activities.Run,
            Message = $"Raster execution telemetry ({summary.Outcome.ToString().ToLowerInvariant()}).",
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [LogMetadataKey] = json,
            },
        };

        return context.AppendLogAsync(entry, cancellationToken);
    }

    public static (RasterTelemetryOutcome Outcome, string ReasonCode) ClassifyResult(JobExecutionResult result)
        => result.Status == ExecutionJobStatus.Succeeded
            ? (RasterTelemetryOutcome.Succeeded, "ok")
            : (RasterTelemetryOutcome.Failed, "execution-failed");
}
