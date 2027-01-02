// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;

namespace Honua.Core.Features.Geoprocessing.Raster;

public static class RasterExecutionTelemetry
{
    public const int MinimumSupportedVersion = 1;

    public const int CurrentVersion = 1;

    public static class Activities
    {
        public const string Submit = "raster.execution.submit";
        public const string Queue = "raster.execution.queue";
        public const string Start = "raster.execution.start";
        public const string ResolveSource = "raster.source.resolve";
        public const string Run = "raster.execution.run";
        public const string Publish = "raster.execution.publish";
        public const string Register = "raster.execution.register";
        public const string Cleanup = "raster.execution.cleanup";
        public const string Cancel = "raster.execution.cancel";
        public const string ArtifactIo = "raster.artifact.io";
    }

    public static class Metrics
    {
        public const string AdmissionRejections = "raster.execution.admission.rejections";
        public const string Failures = "raster.execution.failures";
        public const string SyncToAsyncPromotions = "raster.execution.promotions";
        public const string PhaseDuration = "raster.execution.phase.duration";
        public const string QueueAge = "raster.execution.queue.age";
        public const string EstimatedCells = "raster.execution.estimated.cells";
        public const string ActualCells = "raster.execution.actual.cells";
        public const string EstimatedBytes = "raster.execution.estimated.bytes";
        public const string ActualBytes = "raster.execution.actual.bytes";
        public const string ArtifactIoBytes = "raster.artifact.io.bytes";
        public const string ArtifactIoRequests = "raster.artifact.io.requests";
        public const string ArtifactIoDuration = "raster.artifact.io.duration";
        public const string ArtifactSizeBytes = "raster.artifact.size.bytes";
        public const string SourceResolutionDuration = "raster.source.resolve.duration";
        public const string CacheOperations = "raster.artifact.cache.operations";
        public const string WorkerPeakRss = "raster.worker.peak.rss";
        public const string WorkerPeakScratch = "raster.worker.peak.scratch";
        public const string WorkerScratchAvailableRatio = "raster.worker.scratch.available.ratio";
        public const string BatchRequestedVcpus = "raster.batch.requested.vcpus";
        public const string BatchRequestedMemory = "raster.batch.requested.memory";
        public const string BatchRequestedGpus = "raster.batch.requested.gpus";
        public const string BatchAttempts = "raster.batch.attempts";
        public const string BatchStatusTransitions = "raster.batch.status.transitions";
        public const string BatchEstimatedCost = "raster.batch.estimated.cost";
    }

    public static class Dimensions
    {
        public const string Placement = "placement";
        public const string Admission = "admission";
        public const string Outcome = "outcome";
        public const string FailureClass = "failure_class";
        public const string Phase = "phase";
        public const string BackendFamily = "backend_family";
        public const string IoOperation = "io_operation";
        public const string CacheResult = "cache_result";
        public const string PricingModel = "pricing_model";
        public const string BatchStatus = "batch_status";
    }

    public static class TraceAttributes
    {
        public const string ProcessId = "honua.raster.process_id";
        public const string Placement = "honua.raster.placement";
        public const string Backend = "honua.raster.backend";
        public const string WorkerVersion = "honua.raster.worker_version";
        public const string Admission = "honua.raster.admission";
        public const string Outcome = "honua.raster.outcome";
        public const string ReasonCode = "honua.raster.reason_code";
        public const string FailureClass = "honua.raster.failure_class";
        public const string PolicyRef = "honua.raster.policy_ref";
        public const string ConfigurationVersion = "honua.raster.configuration_version";
        public const string BatchStatus = "honua.raster.batch_status";
    }

    // Metric dimensions are strictly allowlisted. Correlation identifiers (job, attempt,
    // tenant, trace), process/version strings, configured backend names, object locators,
    // credentials, SQL text, and native command lines are rejected.
    public static bool IsAllowedMetricDimension(string? name) => name switch
    {
        Dimensions.Placement => true,
        Dimensions.Admission => true,
        Dimensions.Outcome => true,
        Dimensions.FailureClass => true,
        Dimensions.Phase => true,
        Dimensions.BackendFamily => true,
        Dimensions.IoOperation => true,
        Dimensions.CacheResult => true,
        Dimensions.PricingModel => true,
        Dimensions.BatchStatus => true,
        _ => false,
    };

    public static TagList CreateAdmissionMetricTags(
        RasterExecutionPlacement? placement,
        RasterTelemetryAdmissionClass admission,
        RasterTelemetryOutcome outcome) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.Admission, AdmissionValue(admission) },
            { Dimensions.Outcome, OutcomeValue(outcome) },
        };

    public static TagList CreateFailureMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryFailureClass failureClass) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.FailureClass, FailureClassValue(failureClass) },
        };

    public static TagList CreatePromotionMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryOutcome outcome) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.Outcome, OutcomeValue(outcome) },
        };

    public static TagList CreateLifecycleMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryPhase phase,
        RasterTelemetryOutcome outcome) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.Phase, PhaseValue(phase) },
            { Dimensions.Outcome, OutcomeValue(outcome) },
        };

    public static TagList CreateQueueAgeMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryBackendFamily backendFamily) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.BackendFamily, BackendFamilyValue(backendFamily) },
        };

    public static TagList CreateEstimateMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryBackendFamily backendFamily) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.BackendFamily, BackendFamilyValue(backendFamily) },
        };

    public static TagList CreateArtifactIoMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryIoOperation operation,
        RasterTelemetryOutcome outcome) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.IoOperation, IoOperationValue(operation) },
            { Dimensions.Outcome, OutcomeValue(outcome) },
        };

    public static TagList CreateCacheMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryCacheResult result,
        RasterTelemetryOutcome outcome) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.CacheResult, CacheResultValue(result) },
            { Dimensions.Outcome, OutcomeValue(outcome) },
        };

    public static TagList CreateWorkerResourceMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryBackendFamily backendFamily,
        RasterTelemetryOutcome outcome) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.BackendFamily, BackendFamilyValue(backendFamily) },
            { Dimensions.Outcome, OutcomeValue(outcome) },
        };

    public static TagList CreateBatchMetricTags(RasterBatchMetricDimensions dimensions)
    {
        ArgumentNullException.ThrowIfNull(dimensions);
        return new TagList
        {
            { Dimensions.Placement, PlacementValue(dimensions.Placement) },
            { Dimensions.BackendFamily, BackendFamilyValue(dimensions.BackendFamily) },
            { Dimensions.PricingModel, PricingModelValue(dimensions.PricingModel) },
            { Dimensions.BatchStatus, BatchStatusValue(dimensions.BatchStatus) },
            { Dimensions.Outcome, OutcomeValue(dimensions.Outcome) },
        };
    }

    public static RasterTelemetryAdmissionClass ClassifyAdmissionRefusal(string? reasonCode)
        => ClassifyAdmissionRefusalCore(reasonCode) ?? RasterTelemetryAdmissionClass.Unknown;

    public static RasterTelemetryAdmissionClass ClassifyRetryableAdmissionRefusal(string? reasonCode)
        => ClassifyAdmissionRefusalCore(reasonCode) ?? RasterTelemetryAdmissionClass.Health;

    private static RasterTelemetryAdmissionClass? ClassifyAdmissionRefusalCore(string? reasonCode)
        => reasonCode switch
        {
            "capability-missing" => RasterTelemetryAdmissionClass.Capability,
            "policy-denied" => RasterTelemetryAdmissionClass.Policy,
            "health-unavailable" => RasterTelemetryAdmissionClass.Health,
            "capacity-exhausted" => RasterTelemetryAdmissionClass.Capacity,
            "resource-budget-exceeded" => RasterTelemetryAdmissionClass.Resource,
            "security-denied" => RasterTelemetryAdmissionClass.Security,
            "semantic-mismatch" => RasterTelemetryAdmissionClass.Semantic,
            "input-invalid" => RasterTelemetryAdmissionClass.Input,
            "backend-unavailable" => RasterTelemetryAdmissionClass.Backend,
            _ => null,
        };

    public static string PlacementValue(RasterExecutionPlacement? placement) => placement switch
    {
        RasterExecutionPlacement.Local => "local",
        RasterExecutionPlacement.Batch => "batch",
        null => "none",
        _ => throw new ArgumentOutOfRangeException(nameof(placement), placement, "Unknown raster placement."),
    };

    public static string InputResidencyValue(RasterInputResidency residency) => residency switch
    {
        RasterInputResidency.ObjectStore => "object-store",
        RasterInputResidency.StagedArtifact => "staged-artifact",
        RasterInputResidency.Inline => "inline",
        RasterInputResidency.External => "external",
        RasterInputResidency.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(residency), residency, "Unknown raster input residency."),
    };

    public static string AdmissionValue(RasterTelemetryAdmissionClass admission) => admission switch
    {
        RasterTelemetryAdmissionClass.Accepted => "accepted",
        RasterTelemetryAdmissionClass.Capability => "capability",
        RasterTelemetryAdmissionClass.Policy => "policy",
        RasterTelemetryAdmissionClass.Health => "health",
        RasterTelemetryAdmissionClass.Capacity => "capacity",
        RasterTelemetryAdmissionClass.Resource => "resource",
        RasterTelemetryAdmissionClass.Security => "security",
        RasterTelemetryAdmissionClass.Semantic => "semantic",
        RasterTelemetryAdmissionClass.Input => "input",
        RasterTelemetryAdmissionClass.Backend => "backend",
        RasterTelemetryAdmissionClass.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(admission), admission, "Unknown raster admission class."),
    };

    public static string OutcomeValue(RasterTelemetryOutcome outcome) => outcome switch
    {
        RasterTelemetryOutcome.Succeeded => "succeeded",
        RasterTelemetryOutcome.Failed => "failed",
        RasterTelemetryOutcome.Cancelled => "cancelled",
        RasterTelemetryOutcome.TimedOut => "timed-out",
        RasterTelemetryOutcome.Promoted => "promoted",
        RasterTelemetryOutcome.Refused => "refused",
        RasterTelemetryOutcome.InProgress => "in-progress",
        RasterTelemetryOutcome.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown raster outcome."),
    };

    public static string FailureClassValue(RasterTelemetryFailureClass failureClass) => failureClass switch
    {
        RasterTelemetryFailureClass.ScratchCapacity => "scratch-capacity",
        RasterTelemetryFailureClass.MemoryCapacity => "memory-capacity",
        RasterTelemetryFailureClass.TimeLimit => "time-limit",
        RasterTelemetryFailureClass.ArtifactStorage => "artifact-storage",
        RasterTelemetryFailureClass.Algorithm => "algorithm",
        RasterTelemetryFailureClass.Input => "input",
        RasterTelemetryFailureClass.Other => "other",
        _ => throw new ArgumentOutOfRangeException(nameof(failureClass), failureClass, "Unknown raster failure class."),
    };

    public static string PhaseValue(RasterTelemetryPhase phase) => phase switch
    {
        RasterTelemetryPhase.Queue => "queue",
        RasterTelemetryPhase.Start => "start",
        RasterTelemetryPhase.Run => "run",
        RasterTelemetryPhase.Publish => "publish",
        RasterTelemetryPhase.Register => "register",
        RasterTelemetryPhase.Cleanup => "cleanup",
        RasterTelemetryPhase.Cancel => "cancel",
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, "Unknown raster lifecycle phase."),
    };

    public static string BackendFamilyValue(RasterTelemetryBackendFamily family) => family switch
    {
        RasterTelemetryBackendFamily.LocalNative => "local-native",
        RasterTelemetryBackendFamily.AwsBatch => "aws-batch",
        RasterTelemetryBackendFamily.OtherRemote => "other-remote",
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown raster backend family."),
    };

    public static string IoOperationValue(RasterTelemetryIoOperation operation) => operation switch
    {
        RasterTelemetryIoOperation.Read => "read",
        RasterTelemetryIoOperation.RangeRead => "range-read",
        RasterTelemetryIoOperation.Write => "write",
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown raster I/O operation."),
    };

    public static string CacheResultValue(RasterTelemetryCacheResult result) => result switch
    {
        RasterTelemetryCacheResult.Hit => "hit",
        RasterTelemetryCacheResult.Miss => "miss",
        RasterTelemetryCacheResult.Bypass => "bypass",
        RasterTelemetryCacheResult.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, "Unknown raster cache result."),
    };

    public static string PricingModelValue(RasterBatchPricingModel model) => model switch
    {
        RasterBatchPricingModel.OnDemand => "on-demand",
        RasterBatchPricingModel.Spot => "spot",
        RasterBatchPricingModel.Blended => "blended",
        RasterBatchPricingModel.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(model), model, "Unknown raster Batch pricing model."),
    };

    public static string BatchStatusValue(RasterBatchJobStatus status) => status switch
    {
        RasterBatchJobStatus.Submitted => "submitted",
        RasterBatchJobStatus.Pending => "pending",
        RasterBatchJobStatus.Runnable => "runnable",
        RasterBatchJobStatus.Starting => "starting",
        RasterBatchJobStatus.Running => "running",
        RasterBatchJobStatus.Succeeded => "succeeded",
        RasterBatchJobStatus.Failed => "failed",
        RasterBatchJobStatus.Cancelled => "cancelled",
        RasterBatchJobStatus.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown raster Batch status."),
    };
}
