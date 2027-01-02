// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Infrastructure.SharedCaching;

internal enum TileWarmOutcome
{
    Warmed,
    Failed,
}

internal enum TileWarmTriggerKind
{
    Purge,
    Admin,
}

internal interface ITileCacheWarmRequester
{
    Task<TileWarmOutcome> RequestAsync(Uri targetUri, CancellationToken cancellationToken);
}

internal sealed class HttpTileCacheWarmRequester(IHttpClientFactory httpClientFactory) : ITileCacheWarmRequester
{
    internal const string HttpClientName = "honua-cache-warmer";
    internal const string DefaultAcceptEncoding = "gzip, deflate, br";

    public async Task<TileWarmOutcome> RequestAsync(Uri targetUri, CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            request.Headers.TryAddWithoutValidation(HotTileTracker.WarmRequestHeader, "1");
            if (request.Headers.AcceptEncoding.Count == 0 && client.DefaultRequestHeaders.AcceptEncoding.Count == 0)
            {
                request.Headers.TryAddWithoutValidation(HeaderNames.AcceptEncoding, DefaultAcceptEncoding);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode ? TileWarmOutcome.Warmed : TileWarmOutcome.Failed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return TileWarmOutcome.Failed;
        }
    }
}

internal sealed record PostPurgeTileWarmingDependencies
{
    public IOptionsMonitor<SharedCacheOptions>? Options { get; init; }

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public ILogger<PostPurgeTileWarmingService>? Logger { get; init; }

    public CancellationToken ApplicationStopping { get; init; }
}

internal sealed record TileWarmRequest
{
    public TileWarmTriggerKind Trigger { get; init; } = TileWarmTriggerKind.Admin;

    public string? ServiceId { get; init; }

    public string? LayerId { get; init; }

    public IReadOnlyCollection<string>? PurgeTargets { get; init; }

    public IReadOnlyList<string>? ExplicitPaths { get; init; }

    public int? MaxTiles { get; init; }
}

internal sealed record TileWarmRunResult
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

internal sealed record PostPurgeTileWarmingStatus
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

    public TileWarmRunResult? LastRun { get; init; }

    public required HotTileTrackerSnapshot Tracker { get; init; }
}

internal sealed class WarmCounters
{
    public int Succeeded;
    public int Failed;
}

internal readonly record struct WarmDispatchItem
{
    public required Uri TargetUri { get; init; }

    public required string Trigger { get; init; }

    public required SemaphoreSlim Gate { get; init; }

    public required WarmCounters Counters { get; init; }
}

internal readonly record struct WarmBatchContext
{
    public required Uri BaseUri { get; init; }

    public required string[] Paths { get; init; }

    public required SharedCacheWarmingOptions Options { get; init; }

    public required string TriggerName { get; init; }
}
