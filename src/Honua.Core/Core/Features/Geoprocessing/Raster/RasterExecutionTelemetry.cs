// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json.Serialization;

namespace Honua.Core.Features.Geoprocessing.Raster;

public enum RasterExecutionPlacement
{
    [JsonStringEnumMemberName("local")]
    Local,

    [JsonStringEnumMemberName("batch")]
    Batch,
}

public enum RasterInputResidency
{
    [JsonStringEnumMemberName("object-store")]
    ObjectStore,

    [JsonStringEnumMemberName("staged-artifact")]
    StagedArtifact,

    [JsonStringEnumMemberName("inline")]
    Inline,

    [JsonStringEnumMemberName("external")]
    External,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

public enum RasterTelemetryAdmissionClass
{
    [JsonStringEnumMemberName("accepted")]
    Accepted,

    [JsonStringEnumMemberName("capability")]
    Capability,

    [JsonStringEnumMemberName("policy")]
    Policy,

    [JsonStringEnumMemberName("health")]
    Health,

    [JsonStringEnumMemberName("capacity")]
    Capacity,

    [JsonStringEnumMemberName("resource")]
    Resource,

    [JsonStringEnumMemberName("security")]
    Security,

    [JsonStringEnumMemberName("semantic")]
    Semantic,

    [JsonStringEnumMemberName("input")]
    Input,

    [JsonStringEnumMemberName("backend")]
    Backend,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

public enum RasterTelemetryOutcome
{
    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    [JsonStringEnumMemberName("timed-out")]
    TimedOut,

    [JsonStringEnumMemberName("promoted")]
    Promoted,

    [JsonStringEnumMemberName("refused")]
    Refused,
}

public enum RasterTelemetryPhase
{
    [JsonStringEnumMemberName("queue")]
    Queue,

    [JsonStringEnumMemberName("start")]
    Start,

    [JsonStringEnumMemberName("run")]
    Run,

    [JsonStringEnumMemberName("publish")]
    Publish,

    [JsonStringEnumMemberName("register")]
    Register,

    [JsonStringEnumMemberName("cleanup")]
    Cleanup,

    [JsonStringEnumMemberName("cancel")]
    Cancel,
}

public enum RasterTelemetryBackendFamily
{
    [JsonStringEnumMemberName("local-native")]
    LocalNative,

    [JsonStringEnumMemberName("aws-batch")]
    AwsBatch,

    [JsonStringEnumMemberName("other-remote")]
    OtherRemote,
}

public enum RasterTelemetryIoOperation
{
    [JsonStringEnumMemberName("read")]
    Read,

    [JsonStringEnumMemberName("range-read")]
    RangeRead,

    [JsonStringEnumMemberName("write")]
    Write,
}

public enum RasterTelemetryCacheResult
{
    [JsonStringEnumMemberName("hit")]
    Hit,

    [JsonStringEnumMemberName("miss")]
    Miss,

    [JsonStringEnumMemberName("bypass")]
    Bypass,

    [JsonStringEnumMemberName("error")]
    Error,
}

public enum RasterBatchPricingModel
{
    [JsonStringEnumMemberName("on-demand")]
    OnDemand,

    [JsonStringEnumMemberName("spot")]
    Spot,

    [JsonStringEnumMemberName("blended")]
    Blended,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

public enum RasterBatchJobStatus
{
    [JsonStringEnumMemberName("submitted")]
    Submitted,

    [JsonStringEnumMemberName("pending")]
    Pending,

    [JsonStringEnumMemberName("runnable")]
    Runnable,

    [JsonStringEnumMemberName("starting")]
    Starting,

    [JsonStringEnumMemberName("running")]
    Running,

    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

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

    public static TagList CreateBatchMetricTags(
        RasterExecutionPlacement placement,
        RasterTelemetryBackendFamily backendFamily,
        RasterBatchPricingModel pricingModel,
        RasterBatchJobStatus batchStatus,
        RasterTelemetryOutcome outcome) => new()
        {
            { Dimensions.Placement, PlacementValue(placement) },
            { Dimensions.BackendFamily, BackendFamilyValue(backendFamily) },
            { Dimensions.PricingModel, PricingModelValue(pricingModel) },
            { Dimensions.BatchStatus, BatchStatusValue(batchStatus) },
            { Dimensions.Outcome, OutcomeValue(outcome) },
        };

    public static RasterTelemetryAdmissionClass ClassifyAdmissionRefusal(
        string? reasonCode,
        bool isRetryable) => reasonCode switch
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
            _ => isRetryable ? RasterTelemetryAdmissionClass.Health : RasterTelemetryAdmissionClass.Unknown,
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
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown raster outcome."),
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

public sealed record RasterExecutionEstimateSummary
{
    public required long SourceCount { get; init; }

    public required long BandCount { get; init; }

    public required long ZoneCount { get; init; }

    public required long InputCells { get; init; }

    public required long OutputCells { get; init; }

    public required long DecodedBytes { get; init; }

    public required long ExpectedScratchBytes { get; init; }

    public required bool UsesConservativeValues { get; init; }
}

// Null indicates the executor could not observe a measurement; it never means zero.
public sealed record RasterExecutionActualSummary
{
    public long? InputCells { get; init; }

    public long? OutputCells { get; init; }

    public long? DecodedBytes { get; init; }

    public long? OutputBytes { get; init; }

    public long? ArtifactReadBytes { get; init; }

    public long? ArtifactWriteBytes { get; init; }

    public long? ArtifactRequestCount { get; init; }

    public long? ArtifactRangeRequestCount { get; init; }

    public long? CacheHitCount { get; init; }

    public long? CacheMissCount { get; init; }

    public long? PeakRssBytes { get; init; }

    public long? PeakScratchBytes { get; init; }

    public double? QueueSeconds { get; init; }

    public double? StartSeconds { get; init; }

    public double? RunSeconds { get; init; }

    public double? PublicationSeconds { get; init; }

    public double? RegistrationSeconds { get; init; }

    public double? CancellationSeconds { get; init; }
}

// EstimatedCost is an approximate allocation estimate, not a cloud invoice.
public sealed record RasterBatchCostMetadata
{
    public double? RequestedVcpus { get; init; }

    public long? RequestedMemoryBytes { get; init; }

    public int? RequestedGpuCount { get; init; }

    public long? RequestedScratchBytes { get; init; }

    public int? AttemptCount { get; init; }

    public RasterBatchJobStatus Status { get; init; } = RasterBatchJobStatus.Unknown;

    public double? ObservedRunSeconds { get; init; }

    public decimal? EstimatedCost { get; init; }

    public string? CurrencyCode { get; init; }

    public RasterBatchPricingModel PricingModel { get; init; } = RasterBatchPricingModel.Unknown;

    public string? PricingVersion { get; init; }

    public DateTimeOffset? PricedAt { get; init; }
}

// Versioned execution summary for authenticated job and audit projections.
// Contains no job, attempt, tenant, object-locator, credential, token, SQL, or command-line fields.
public sealed record RasterExecutionTelemetrySummary
{
    public int Version { get; init; } = RasterExecutionTelemetry.CurrentVersion;

    public required RasterExecutionPlacement Placement { get; init; }

    public required RasterTelemetryBackendFamily BackendFamily { get; init; }

    public required string WorkerVersion { get; init; }

    public required IReadOnlyList<RasterInputResidency> InputResidencies { get; init; }

    public required RasterTelemetryAdmissionClass Admission { get; init; }

    public required RasterTelemetryOutcome Outcome { get; init; }

    public required string ReasonCode { get; init; }

    public required RasterExecutionEstimateSummary Estimate { get; init; }

    public required RasterExecutionActualSummary Actual { get; init; }

    public RasterBatchCostMetadata? Batch { get; init; }
}
