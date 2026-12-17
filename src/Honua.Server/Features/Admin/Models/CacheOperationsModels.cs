// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.Models;

internal sealed class CacheHealthResponse
{
    public bool IsHealthy { get; init; }

    public bool IsUsingFallback { get; init; }

    public bool CacheEnabled { get; init; }

    public string? KeyPrefix { get; init; }

    public int DefaultTtlSeconds { get; init; }

    public string? MetricsEndpoint { get; init; }

    public DateTimeOffset GeneratedAt { get; init; }
}

internal sealed class CacheStatisticsResponse
{
    public required DateTimeOffset GeneratedAt { get; init; }
    public required long Hits { get; init; }
    public required long Misses { get; init; }
    public required long Evictions { get; init; }
    public required double HitRatio { get; init; }
    public required double MissRatio { get; init; }
    public required string Backend { get; init; }
    public required bool IsUsingFallback { get; init; }
    public required int LocalKeyCount { get; init; }
    public long? DistributedKeyCount { get; init; }
    public required IReadOnlyDictionary<string, CacheTypeStatisticsResponse> Types { get; init; }
}

internal sealed class CacheTypeStatisticsResponse
{
    public required long Hits { get; init; }
    public required long Misses { get; init; }
    public required long Evictions { get; init; }
    public required double HitRatio { get; init; }
    public required double MissRatio { get; init; }
}

internal sealed class CacheOperationsInvalidationRequest
{
    public string? KeyPattern { get; init; }

    public string? ServiceId { get; init; }

    public int? LayerId { get; init; }

    public string? Scope { get; init; }
}

internal sealed class CacheOperationsInvalidationResponse
{
    public bool Invalidated { get; init; }

    public string? Scope { get; init; }

    public string? Detail { get; init; }
}

internal sealed class CacheWarmingTriggerRequest
{
    public string? ServiceId { get; init; }

    public int? LayerId { get; init; }

    public int? MaxTiles { get; init; }

    public IReadOnlyList<string>? Paths { get; init; }
}

internal sealed class CacheWarmingRunResponse
{
    public required string Trigger { get; init; }

    public required int Attempted { get; init; }

    public required int Succeeded { get; init; }

    public required int Failed { get; init; }

    public required int Skipped { get; init; }

    public string? SkippedReason { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required DateTimeOffset CompletedAt { get; init; }
}

internal sealed class CacheWarmingHotTileResponse
{
    public required string Path { get; init; }

    public string? ServiceId { get; init; }

    public string? LayerId { get; init; }

    public required long HitCount { get; init; }

    public required DateTimeOffset LastRequestedAt { get; init; }
}

internal sealed class CacheWarmingStatusResponse
{
    public required bool Enabled { get; init; }

    public required bool BaseUrlConfigured { get; init; }

    public required bool IsRunning { get; init; }

    public required int MaxTilesPerWarm { get; init; }

    public required int MaxRequestsPerSecond { get; init; }

    public required int MaxConcurrency { get; init; }

    public required int CooldownSeconds { get; init; }

    public required long TotalRuns { get; init; }

    public required long TotalWarmed { get; init; }

    public required long TotalFailed { get; init; }

    public required int TrackedTileCount { get; init; }

    public required int MaxTrackedTiles { get; init; }

    public required long TotalTrackedRequests { get; init; }

    public CacheWarmingRunResponse? LastRun { get; init; }

    public required IReadOnlyList<CacheWarmingHotTileResponse> TopHotTiles { get; init; }
}
