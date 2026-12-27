// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;

namespace Honua.Infrastructure.Monitoring;

public sealed class OpsFindingsOptions
{
    public const string SectionName = "Observability:OpsFindings";

    [Range(1, long.MaxValue)]
    public long AlertDispatchPendingBacklogThreshold { get; set; } = 250;

    [Range(1, long.MaxValue)]
    public long AlertDispatchDeadLetterThreshold { get; set; } = 1;

    [Range(1, int.MaxValue)]
    public int GpQueueDepthThreshold { get; set; } = 200;

    [Range(1, 1440)]
    public double QueuedJobStartThresholdMinutes { get; set; } = 15;

    [Range(1, 300)]
    public double SourceReadTimeoutSeconds { get; set; } = 15;

    [Range(0.01, 1.0)]
    public double DbPoolUtilizationThreshold { get; set; } = 0.9;

    [Range(1, long.MaxValue)]
    public long DbConnectionAcquisitionTimeoutThreshold { get; set; } = 5;

    [Range(0.01, 0.9)]
    public double DbBoundedAdmissionTuneDownFraction { get; set; } = 0.25;

    [Range(1, double.MaxValue)]
    public double ServingLatencyP95ThresholdMs { get; set; } = 2000;

    [Range(0.0001, 1.0)]
    public double ServingErrorRateThreshold { get; set; } = 0.05;

    [Range(1, double.MaxValue)]
    public double ServingLatencyP99ThresholdMs { get; set; } = 5000;

    [Range(1.0, double.MaxValue)]
    public double ServingErrorBudgetBurnRateThreshold { get; set; } = 2.0;

    [Range(1, long.MaxValue)]
    public long ServingLatencyMinSampleCount { get; set; } = 20;

    // The rolling window each persisted latency bucket covers; keep it equal to Tracing:ServingLatencyWindowSeconds.
    [Range(1, 1440)]
    public double ServingLatencyLookbackMinutes { get; set; } = 5;

    // A breach must hold over this many consecutive lookback windows before a finding opens.
    [Range(1, 60)]
    public int ServingLatencyBreachWindowCount { get; set; } = 3;

    // Requests that finish within this long after the process starts do not count toward serving latency.
    [Range(0, 120)]
    public double ServingLatencyWarmUpMinutes { get; set; } = 10;

    // A quiet open serving finding stays open this long before expiring without a new measurement.
    [Range(1, 1440)]
    public double ServingLatencyQuietRetentionMinutes { get; set; } = 60;

    // Per-resource server error finding thresholds.
    [Range(1, long.MaxValue)]
    public long ServingResourceErrorMinCount { get; set; } = 5;

    [Range(1, long.MaxValue)]
    public long ServingResourceErrorMinRequests { get; set; } = 10;

    [Range(0.01, 1.0)]
    public double ServingResourceErrorRateThreshold { get; set; } = 0.2;

    // The cache hit ratio is not judged until the cache has seen this many lookups.
    [Range(1, long.MaxValue)]
    public long CacheHitRatioMinLookups { get; set; } = 200;

    [Range(0.01, 1.0)]
    public double CacheHitRatioTarget { get; set; } = 0.5;

    [Range(1, 3600)]
    public double CacheInvalidationLagThresholdSeconds { get; set; } = 30;

    [Range(1, 10000)]
    public int CacheWildcardPurgesPerHourThreshold { get; set; } = 10;

    [Range(1, 10000)]
    public int CacheFailedPurgesThreshold { get; set; } = 1;

    [Range(2, 10000)]
    public int CacheVariantsPerKeyThreshold { get; set; } = 64;
}
