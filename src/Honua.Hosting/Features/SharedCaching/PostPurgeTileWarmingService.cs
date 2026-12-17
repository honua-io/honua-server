// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.SharedCaching;

// Re-requests the most requested public tiles after a CDN purge at a bounded, rate-limited pace.
internal sealed partial class PostPurgeTileWarmingService(
    HotTileTracker tracker,
    ITileCacheWarmRequester requester,
    PostPurgeTileWarmingDependencies? dependencies = null) : IDisposable
{
    private readonly IOptionsMonitor<SharedCacheOptions>? _options = dependencies?.Options;
    private readonly TimeProvider _clock = dependencies?.TimeProvider ?? TimeProvider.System;
    private readonly ILogger? _logger = dependencies?.Logger;
    private readonly CancellationToken _stopping = dependencies?.ApplicationStopping ?? CancellationToken.None;

    private readonly Lock _stateGate = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);

    private DateTimeOffset _lastAutoWarmAt = DateTimeOffset.MinValue;
    private bool _autoWarmScheduled;
    private bool _isRunning;
    private long _totalRuns;
    private long _totalWarmed;
    private long _totalFailed;
    private TileWarmRunResult? _lastRun;

    internal void NotifyPurgeSubmitted(IReadOnlyCollection<string> purgedTargets)
    {
        if (purgedTargets.Count == 0 || _stopping.IsCancellationRequested)
        {
            return;
        }

        var warming = CurrentWarmingOptions();
        if (!warming.Enabled || warming.ResolveBaseUri() is null)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        lock (_stateGate)
        {
            if (_autoWarmScheduled || now - _lastAutoWarmAt < warming.EffectiveCooldown)
            {
                return;
            }

            _autoWarmScheduled = true;
            _lastAutoWarmAt = now;
        }

        string[] snapshotTargets = [.. purgedTargets];
        _ = RunPostPurgeWarmAsync(snapshotTargets);
    }

    internal async Task<TileWarmRunResult> WarmNowAsync(TileWarmRequest request, CancellationToken cancellationToken)
    {
        var startedAt = _clock.GetUtcNow();
        var triggerName = request.Trigger == TileWarmTriggerKind.Purge ? "purge" : "admin";
        var warming = CurrentWarmingOptions();
        var baseUri = warming.ResolveBaseUri();
        if (baseUri is null)
        {
            return CreateSkippedResult(triggerName, startedAt, "SharedCache:Warming:WarmBaseUrl is not configured.");
        }

        var paths = ResolveTargetPaths(request, warming);
        if (paths.Length == 0)
        {
            return CreateSkippedResult(triggerName, startedAt, "No hot tiles matched the warming target.");
        }

        var batch = new WarmBatchContext
        {
            BaseUri = baseUri,
            Paths = paths,
            Options = warming,
            TriggerName = triggerName,
        };
        return await RunLockedWarmBatchAsync(batch, startedAt, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TileWarmRunResult> RunLockedWarmBatchAsync(
        WarmBatchContext batch,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        MarkRunning();
        var startedTicks = Stopwatch.GetTimestamp();
        try
        {
            var (succeeded, failed) = await ExecuteBoundedWarmAsync(batch, cancellationToken).ConfigureAwait(false);
            var result = new TileWarmRunResult
            {
                Trigger = batch.TriggerName,
                Attempted = batch.Paths.Length,
                Succeeded = succeeded,
                Failed = failed,
                Skipped = 0,
                StartedAt = startedAt,
                CompletedAt = _clock.GetUtcNow(),
            };
            RecordCompletedRun(result);
            SharedCacheMetrics.RecordWarmDuration(batch.TriggerName, Stopwatch.GetElapsedTime(startedTicks));
            return result;
        }
        finally
        {
            MarkIdle();
            _runGate.Release();
        }
    }

    internal PostPurgeTileWarmingStatus GetStatus()
    {
        var warming = CurrentWarmingOptions();
        var baseConfigured = warming.ResolveBaseUri() is not null;
        lock (_stateGate)
        {
            return new PostPurgeTileWarmingStatus
            {
                Enabled = warming.Enabled,
                BaseUrlConfigured = baseConfigured,
                IsRunning = _isRunning,
                MaxTilesPerWarm = warming.EffectiveMaxTilesPerWarm,
                MaxRequestsPerSecond = warming.EffectiveMaxRequestsPerSecond,
                MaxConcurrency = warming.EffectiveMaxConcurrency,
                CooldownSeconds = (int)warming.EffectiveCooldown.TotalSeconds,
                TotalRuns = _totalRuns,
                TotalWarmed = _totalWarmed,
                TotalFailed = _totalFailed,
                LastRun = _lastRun,
                Tracker = tracker.GetSnapshot(topLimit: 20),
            };
        }
    }

    private async Task RunPostPurgeWarmAsync(string[] purgedTargets)
    {
        await Task.Yield();
        try
        {
            var request = new TileWarmRequest
            {
                Trigger = TileWarmTriggerKind.Purge,
                PurgeTargets = purgedTargets,
            };
            var result = await WarmNowAsync(request, _stopping).ConfigureAwait(false);
            if (_logger is not null && result.Attempted > 0)
            {
                Log.PostPurgeWarmCompleted(_logger, result.Attempted, result.Succeeded, result.Failed);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Host is shutting down; stop warming quietly.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_logger is not null)
            {
                Log.PostPurgeWarmFailed(_logger, ex);
            }
        }
        finally
        {
            lock (_stateGate)
            {
                _autoWarmScheduled = false;
            }
        }
    }

    private string[] ResolveTargetPaths(TileWarmRequest request, SharedCacheWarmingOptions warming)
    {
        var limit = request.MaxTiles.HasValue
            ? Math.Clamp(request.MaxTiles.Value, 1, warming.EffectiveMaxTilesPerWarm)
            : warming.EffectiveMaxTilesPerWarm;

        if (request.ExplicitPaths is { Count: > 0 } explicitPaths)
        {
            return explicitPaths
                .Where(HotTileTracker.IsValidRelativeTilePath)
                .Distinct(StringComparer.Ordinal)
                .Take(limit)
                .ToArray();
        }

        return tracker
            .SelectHotTiles(new HotTileQuery
            {
                ServiceId = request.ServiceId,
                LayerId = request.LayerId,
                PurgeTargets = request.PurgeTargets,
                MaxResults = limit,
            })
            .Select(static tile => tile.PathAndQuery)
            .ToArray();
    }

    private async Task<(int Succeeded, int Failed)> ExecuteBoundedWarmAsync(
        WarmBatchContext batch,
        CancellationToken cancellationToken)
    {
        using var concurrency = new SemaphoreSlim(batch.Options.EffectiveMaxConcurrency, batch.Options.EffectiveMaxConcurrency);
        var minSpacing = TimeSpan.FromSeconds(1.0 / batch.Options.EffectiveMaxRequestsPerSecond);
        var nextDispatchAt = _clock.GetUtcNow();
        var counters = new WarmCounters();
        var tasks = new List<Task>(batch.Paths.Length);

        try
        {
            foreach (var relativePath in batch.Paths)
            {
                nextDispatchAt = await AcquirePermitAndRateSlotAsync(
                    new WarmSlotRequest(concurrency, nextDispatchAt, minSpacing),
                    cancellationToken).ConfigureAwait(false);
                var item = new WarmDispatchItem
                {
                    TargetUri = new Uri(batch.BaseUri, relativePath),
                    Trigger = batch.TriggerName,
                    Gate = concurrency,
                    Counters = counters,
                };
                tasks.Add(ExecuteSingleWarmAsync(item, cancellationToken));
            }
        }
        finally
        {
            await AwaitAllQuietlyAsync(tasks).ConfigureAwait(false);
        }

        return (Volatile.Read(ref counters.Succeeded), Volatile.Read(ref counters.Failed));
    }

    private async Task<DateTimeOffset> AcquirePermitAndRateSlotAsync(
        WarmSlotRequest slot,
        CancellationToken cancellationToken)
    {
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = _clock.GetUtcNow();
            if (slot.NextDispatchAt > now)
            {
                await Task.Delay(slot.NextDispatchAt - now, _clock, cancellationToken).ConfigureAwait(false);
            }

            return _clock.GetUtcNow() + slot.MinSpacing;
        }
        catch
        {
            slot.Gate.Release();
            throw;
        }
    }

    private static async Task AwaitAllQuietlyAsync(List<Task> tasks)
    {
        if (tasks.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when cancellation aborts in-flight warm requests.
        }
    }

    private async Task ExecuteSingleWarmAsync(WarmDispatchItem item, CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await requester.RequestAsync(item.TargetUri, cancellationToken).ConfigureAwait(false);
            if (outcome == TileWarmOutcome.Warmed)
            {
                Interlocked.Increment(ref item.Counters.Succeeded);
                SharedCacheMetrics.RecordWarmAttempt(item.Trigger, "warmed");
            }
            else
            {
                Interlocked.Increment(ref item.Counters.Failed);
                SharedCacheMetrics.RecordWarmAttempt(item.Trigger, "failed");
            }
        }
        finally
        {
            item.Gate.Release();
        }
    }

    private TileWarmRunResult CreateSkippedResult(string triggerName, DateTimeOffset startedAt, string reason)
    {
        SharedCacheMetrics.RecordWarmAttempt(triggerName, "skipped");
        return new TileWarmRunResult
        {
            Trigger = triggerName,
            Attempted = 0,
            Succeeded = 0,
            Failed = 0,
            Skipped = 1,
            SkippedReason = reason,
            StartedAt = startedAt,
            CompletedAt = _clock.GetUtcNow(),
        };
    }

    private void RecordCompletedRun(TileWarmRunResult result)
    {
        lock (_stateGate)
        {
            _totalRuns++;
            _totalWarmed += result.Succeeded;
            _totalFailed += result.Failed;
            _lastRun = result;
        }
    }

    private void MarkRunning()
    {
        lock (_stateGate)
        {
            _isRunning = true;
        }
    }

    private void MarkIdle()
    {
        lock (_stateGate)
        {
            _isRunning = false;
        }
    }

    private SharedCacheWarmingOptions CurrentWarmingOptions()
        => _options?.CurrentValue.Warming ?? new SharedCacheWarmingOptions();

    public void Dispose() => _runGate.Dispose();

    private readonly record struct WarmSlotRequest(
        SemaphoreSlim Gate,
        DateTimeOffset NextDispatchAt,
        TimeSpan MinSpacing);

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 10325,
            Level = LogLevel.Information,
            Message = "Post-purge hot-tile warming completed: attempted={Attempted} succeeded={Succeeded} failed={Failed}.")]
        public static partial void PostPurgeWarmCompleted(ILogger logger, int attempted, int succeeded, int failed);

        [LoggerMessage(
            EventId = 10326,
            Level = LogLevel.Warning,
            Message = "Post-purge hot-tile warming failed unexpectedly.")]
        public static partial void PostPurgeWarmFailed(ILogger logger, Exception exception);
    }
}
