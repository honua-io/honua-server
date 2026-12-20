// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Geoprocessing.Raster;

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
