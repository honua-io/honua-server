// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalRasterExecutionTelemetry
{
    private const string AwsBatchJobIdEnvVar = "AWS_BATCH_JOB_ID";
    private const string UnknownWorkerVersion = "unknown";

    private static readonly ActivitySource RasterActivitySource = new(RasterExecutionMetrics.MeterName);

    public static RasterExecutionPlacement ResolvePlacement()
        => ResolvePlacement(Environment.GetEnvironmentVariable(AwsBatchJobIdEnvVar));

    internal static RasterExecutionPlacement ResolvePlacement(string? awsBatchJobId)
        => string.IsNullOrWhiteSpace(awsBatchJobId)
            ? RasterExecutionPlacement.Local
            : RasterExecutionPlacement.Batch;

    public static string ResolveWorkerVersion()
        => typeof(GdalRasterExecutionTelemetry).Assembly.GetName().Version?.ToString()
            ?? UnknownWorkerVersion;

    public static Activity? StartRun(ExecutionJobRecord job)
        => RasterActivitySource.StartActivity(
            RasterExecutionTelemetry.Activities.Run,
            ActivityKind.Internal,
            parentContext: default,
            tags: null,
            links: SubmissionTraceLink.Create(job.Audit));

    public static async Task EmitAsync(
        IJobExecutionContext context,
        RasterExecutionTelemetrySummary summary,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(summary);

        RasterExecutionMetrics.Record(summary);
        await context.RecordRasterExecutionAsync(summary, cancellationToken).ConfigureAwait(false);
        await context.AppendLogAsync(CreateLogEntry(summary), cancellationToken).ConfigureAwait(false);
    }

    public static void Describe(Activity? run, RasterExecutionTelemetrySummary summary)
    {
        if (run is null)
        {
            return;
        }

        run.SetTag(RasterExecutionTelemetry.TraceAttributes.Placement, RasterExecutionTelemetry.PlacementValue(summary.Placement));
        run.SetTag(RasterExecutionTelemetry.TraceAttributes.WorkerVersion, summary.WorkerVersion);
        run.SetTag(RasterExecutionTelemetry.TraceAttributes.Admission, RasterExecutionTelemetry.AdmissionValue(summary.Admission));
        run.SetTag(RasterExecutionTelemetry.TraceAttributes.Outcome, RasterExecutionTelemetry.OutcomeValue(summary.Outcome));
        run.SetTag(RasterExecutionTelemetry.TraceAttributes.ReasonCode, summary.ReasonCode);
        if (summary.FailureClass is { } failureClass)
        {
            run.SetTag(RasterExecutionTelemetry.TraceAttributes.FailureClass, RasterExecutionTelemetry.FailureClassValue(failureClass));
            run.SetStatus(ActivityStatusCode.Error);
        }
    }

    private static ExecutionLogEntry CreateLogEntry(RasterExecutionTelemetrySummary summary) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        Level = summary.Outcome == RasterTelemetryOutcome.Succeeded ? ExecutionLogLevel.Info : ExecutionLogLevel.Warning,
        Phase = RasterExecutionTelemetry.Activities.Run,
        Message = $"Raster execution {RasterExecutionTelemetry.OutcomeValue(summary.Outcome)}.",
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RasterExecutionTelemetry.TraceAttributes.ReasonCode] = summary.ReasonCode,
        },
    };
}
