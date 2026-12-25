// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Geoprocessing.Raster;

// What the request implied before any pixel was processed. Null means the request did not say; it
// never means zero.
public sealed record RasterExecutionEstimateSummary
{
    public required long SourceCount { get; init; }

    public long? BandCount { get; init; }

    public long? ZoneCount { get; init; }

    public long? InputCells { get; init; }

    public long? OutputCells { get; init; }

    public long? DecodedBytes { get; init; }

    // The input artifacts plus one uncompressed copy of the inputs.
    public long? ExpectedScratchBytes { get; init; }

    // True when a value was taken from the opened input because the request did not declare it.
    public required bool UsesMeasuredInput { get; init; }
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

    // Object-store operations the worker asked for; one operation can take several provider requests.
    public long? ArtifactRequestCount { get; init; }

    public long? ArtifactReadRequestCount { get; init; }

    public long? ArtifactWriteRequestCount { get; init; }

    public long? ArtifactReadFailureCount { get; init; }

    public long? ArtifactWriteFailureCount { get; init; }

    public double? ArtifactReadSeconds { get; init; }

    public double? ArtifactWriteSeconds { get; init; }

    public long? ArtifactRangeRequestCount { get; init; }

    public long? CacheHitCount { get; init; }

    public long? CacheMissCount { get; init; }

    public long? CacheBypassCount { get; init; }

    // The largest resident set of any single native tool process.
    public long? PeakRssBytes { get; init; }

    public long? PeakScratchBytes { get; init; }

    // From submission to the first claim; null on a retry, whose wait includes the earlier attempts.
    public double? QueueSeconds { get; init; }

    // From the claim until the raster dispatcher took the job.
    public double? StartSeconds { get; init; }

    // The whole dispatch, publication and registration included.
    public double? RunSeconds { get; init; }

    // Time spent writing output bytes to the artifact store.
    public double? PublicationSeconds { get; init; }

    // Time spent recording output references on the durable job.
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

    public RasterTelemetryFailureClass? FailureClass { get; init; }

    public required RasterExecutionEstimateSummary Estimate { get; init; }

    public required RasterExecutionActualSummary Actual { get; init; }

    public RasterBatchCostMetadata? Batch { get; init; }
}
