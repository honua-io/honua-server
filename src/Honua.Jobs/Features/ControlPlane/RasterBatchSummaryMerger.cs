// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.ControlPlane;

internal static class RasterBatchSummaryMerger
{
    internal static string? Merge(
        string? existingRasterExecutionJson,
        ExecutionJobStatus jobStatus,
        RasterBatchCostMetadata? batchTelemetry)
    {
        if (batchTelemetry is null)
        {
            return MergeTerminalStatusWithoutBatch(existingRasterExecutionJson, jobStatus);
        }

        var existing = RasterExecutionTelemetryJson.TryDeserialize(existingRasterExecutionJson);
        if (existing is not null)
        {
            return RasterExecutionTelemetryJson.Serialize(
                MergeExistingSummary(existing, jobStatus, batchTelemetry));
        }

        var outcome = MapJobOutcome(jobStatus, batchTelemetry.Status);
        var summary = new RasterExecutionTelemetrySummary
        {
            Placement = RasterExecutionPlacement.Batch,
            BackendFamily = RasterTelemetryBackendFamily.AwsBatch,
            WorkerVersion = "unknown",
            InputResidencies = [RasterInputResidency.Unknown],
            Admission = RasterTelemetryAdmissionClass.Accepted,
            Outcome = outcome,
            ReasonCode = MapReasonCode(jobStatus, batchTelemetry.Status),
            FailureClass = MapFailureClass(outcome),
            Estimate = new RasterExecutionEstimateSummary
            {
                SourceCount = 0,
                UsesMeasuredInput = false,
            },
            Actual = new RasterExecutionActualSummary(),
            Batch = batchTelemetry,
        };
        return RasterExecutionTelemetryJson.Serialize(summary);
    }

    private static string? MergeTerminalStatusWithoutBatch(
        string? existingRasterExecutionJson,
        ExecutionJobStatus jobStatus)
    {
        if (!jobStatus.IsTerminal())
        {
            return existingRasterExecutionJson;
        }

        var existing = RasterExecutionTelemetryJson.TryDeserialize(existingRasterExecutionJson);
        if (existing is null || !IsServerSynthesizedSummary(existing))
        {
            return existingRasterExecutionJson;
        }

        var batchStatus = existing.Batch?.Status ?? RasterBatchJobStatus.Unknown;
        var outcome = MapJobOutcome(jobStatus, batchStatus);
        return RasterExecutionTelemetryJson.Serialize(existing with
        {
            Outcome = outcome,
            ReasonCode = MapReasonCode(jobStatus, batchStatus),
            FailureClass = MapFailureClass(outcome),
        });
    }

    private static RasterExecutionTelemetrySummary MergeExistingSummary(
        RasterExecutionTelemetrySummary existing,
        ExecutionJobStatus jobStatus,
        RasterBatchCostMetadata batchTelemetry)
    {
        var mergedBatch = MergeBatchMetadata(existing.Batch, batchTelemetry);
        if (!IsServerSynthesizedSummary(existing))
        {
            return existing with { Batch = mergedBatch };
        }

        var outcome = MapJobOutcome(jobStatus, batchTelemetry.Status);
        return existing with
        {
            Outcome = outcome,
            ReasonCode = MapReasonCode(jobStatus, batchTelemetry.Status),
            FailureClass = MapFailureClass(outcome),
            Batch = mergedBatch,
        };
    }

    internal static string PreserveBatchOnWorkerSummary(
        string? existingRasterExecutionJson,
        RasterExecutionTelemetrySummary workerSummary)
    {
        var existingBatch = RasterExecutionTelemetryJson.TryDeserialize(existingRasterExecutionJson)?.Batch;
        if (workerSummary.Batch is not null || existingBatch is null)
        {
            return RasterExecutionTelemetryJson.Serialize(workerSummary);
        }

        // Keep server-owned terminal status, pricing, and metric emission with the reconciler;
        // carry worker runtime only as an ObservedRunSeconds fallback when Batch timestamps are absent.
        var preservedBatch = existingBatch with
        {
            ObservedRunSeconds = existingBatch.ObservedRunSeconds ?? workerSummary.Actual.RunSeconds,
        };
        return RasterExecutionTelemetryJson.Serialize(workerSummary with { Batch = preservedBatch });
    }

    internal static void RecordCommittedObservation(ExecutionJobRecord previous, ExecutionJobRecord persisted)
    {
        var currentBatch = RasterExecutionTelemetryJson.TryDeserialize(persisted.RasterExecutionJson)?.Batch;
        if (currentBatch is null)
        {
            return;
        }

        var previousBatch = RasterExecutionTelemetryJson.TryDeserialize(previous.RasterExecutionJson)?.Batch;
        RasterExecutionMetrics.RecordBatchTransition(previousBatch, currentBatch);
    }

    private static RasterBatchCostMetadata MergeBatchMetadata(
        RasterBatchCostMetadata? existing,
        RasterBatchCostMetadata incoming)
    {
        if (existing is null)
        {
            return incoming;
        }

        // Preserve an already-computed terminal price so repeated polls stay idempotent.
        if (existing.PricedAt.HasValue && incoming.Status == existing.Status)
        {
            return incoming with
            {
                ObservedRunSeconds = incoming.ObservedRunSeconds ?? existing.ObservedRunSeconds,
                EstimatedCost = existing.EstimatedCost,
                CurrencyCode = existing.CurrencyCode ?? incoming.CurrencyCode,
                PricingVersion = existing.PricingVersion ?? incoming.PricingVersion,
                PricedAt = existing.PricedAt,
            };
        }

        return incoming with
        {
            RequestedVcpus = incoming.RequestedVcpus ?? existing.RequestedVcpus,
            RequestedMemoryBytes = incoming.RequestedMemoryBytes ?? existing.RequestedMemoryBytes,
            RequestedGpuCount = incoming.RequestedGpuCount ?? existing.RequestedGpuCount,
            RequestedScratchBytes = incoming.RequestedScratchBytes ?? existing.RequestedScratchBytes,
            AttemptCount = incoming.AttemptCount ?? existing.AttemptCount,
        };
    }

    private static bool IsServerSynthesizedSummary(RasterExecutionTelemetrySummary summary)
        => string.Equals(summary.WorkerVersion, "unknown", StringComparison.Ordinal)
            && summary.ReasonCode.StartsWith("batch-", StringComparison.Ordinal);

    private static RasterTelemetryFailureClass? MapFailureClass(RasterTelemetryOutcome outcome)
        => outcome == RasterTelemetryOutcome.Failed
            ? RasterTelemetryFailureClass.Other
            : null;

    private static RasterTelemetryOutcome MapJobOutcome(
        ExecutionJobStatus jobStatus,
        RasterBatchJobStatus batchStatus) => jobStatus switch
        {
            ExecutionJobStatus.Succeeded => RasterTelemetryOutcome.Succeeded,
            ExecutionJobStatus.Failed => RasterTelemetryOutcome.Failed,
            ExecutionJobStatus.Cancelled => RasterTelemetryOutcome.Cancelled,
            _ => RasterBatchCostEstimator.MapOutcome(batchStatus),
        };

    private static string MapReasonCode(
        ExecutionJobStatus jobStatus,
        RasterBatchJobStatus batchStatus) => jobStatus switch
        {
            ExecutionJobStatus.Succeeded => "batch-succeeded",
            ExecutionJobStatus.Failed => "batch-failed",
            ExecutionJobStatus.Cancelled => "batch-cancelled",
            _ => "batch-" + RasterExecutionTelemetry.BatchStatusValue(batchStatus),
        };
}
