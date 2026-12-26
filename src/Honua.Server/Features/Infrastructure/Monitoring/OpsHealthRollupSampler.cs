// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

// A rollup-store outage is logged and does not affect serving.
internal sealed partial class OpsHealthRollupSampler : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<OpsHealthRollupOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly OpsHealthFlushSignal _flushSignal;
    private readonly ILogger<OpsHealthRollupSampler> _logger;

    private DateTimeOffset _nextMaintenanceUtc = DateTimeOffset.MinValue;

    public OpsHealthRollupSampler(
        IServiceScopeFactory scopeFactory,
        IOptions<OpsHealthRollupOptions> options,
        TimeProvider timeProvider,
        OpsHealthFlushSignal flushSignal,
        ILogger<OpsHealthRollupSampler> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _flushSignal = flushSignal ?? throw new ArgumentNullException(nameof(flushSignal));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _options.Value;
        if (!options.Enabled)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(options.FlushIntervalSeconds);
        if (interval <= TimeSpan.Zero)
        {
            interval = TimeSpan.FromSeconds(45);
        }

        try
        {
            // Randomized initial delay (5-15s) before the periodic loop. Two reasons: (a) it staggers
            // replicas that all restarted together so their flush/downsample/prune passes do not land on
            // the database in lockstep, and (b) short-lived hosts — integration-test servers especially —
            // are torn down before the first flush ever fires, keeping the sampler's background load off
            // hosts that never live long enough to produce useful history.
            var initialJitter = TimeSpan.FromSeconds(Random.Shared.Next(5, 16));
            await Task.Delay(initialJitter, stoppingToken).ConfigureAwait(false);

            // First flush runs one interval after the jitter so startup is never blocked.
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunFlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    internal async Task RunFlushAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var snapshotService = provider.GetRequiredService<IOpsHealthSnapshotService>();
            var store = provider.GetService<IOpsHealthRollupStore>();

            // The cluster-aggregated snapshot (same DTO as GET ops-health) drives the realtime seam.
            var snapshot = await snapshotService.GetAsync(cancellationToken).ConfigureAwait(false);

            if (store is not null)
            {
                await PersistAsync(store, snapshot, cancellationToken).ConfigureAwait(false);
            }

            RaiseFlushed(snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a periodic background rollup flush. A single
        // failed iteration (snapshot/persist outage) must never disturb serving; fail
        // open by degrading to snapshot-only for this interval and keep sampling.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FlushFailed(_logger, ex);
        }
    }

    private async Task PersistAsync(IOpsHealthRollupStore store, OpsHealthSnapshotResponse snapshot, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();

        // A stored sample must name a queue depth, and an unread job store has none: a gap in the history, not zero jobs.
        if (!OpsGpQueueReader.CouldNotRead(snapshot.EvidencePosture?.Sources ?? []))
        {
            await store.WriteSampleAsync(BuildSample(snapshot, now), cancellationToken).ConfigureAwait(false);
        }

        if (now >= _nextMaintenanceUtc)
        {
            var options = _options.Value;
            var pruned = await store.DownsampleAndPruneAsync(now, options.ToRetentionPolicy(), cancellationToken).ConfigureAwait(false);
            _nextMaintenanceUtc = now.AddSeconds(options.MaintenanceIntervalSeconds);
            MaintenanceCompleted(_logger, pruned);
        }
    }

    private OpsHealthRollupSample BuildSample(OpsHealthSnapshotResponse snapshot, DateTimeOffset now)
    {
        // Persist THIS replica's local serving latency (not the cluster-merged view) so cross-replica
        // aggregation on read never double-counts. Vitals come from the composed snapshot.
        var local = HonuaTelemetry.GetServingLatencySnapshot();
        var latency = BuildLatencyPoints(local);

        // Flatten the live snapshot's status×backend GP queue buckets into the persisted breakdown map
        // ("<status>|<backend>" keys) so history can answer which backend/status was backing up.
        var gpBreakdown = new Dictionary<string, int>(snapshot.Geoprocessing.Buckets.Count, StringComparer.Ordinal);
        foreach (var bucket in snapshot.Geoprocessing.Buckets)
        {
            gpBreakdown[$"{bucket.Status}|{bucket.Backend}"] = bucket.Count;
        }

        return new OpsHealthRollupSample
        {
            ReplicaId = _options.Value.ResolveReplicaId(),
            CapturedAt = now,
            Latency = latency,
            Vitals = new OpsHealthVitalsPoint
            {
                OverallStatus = snapshot.OverallStatus,
                GpQueueTotal = snapshot.Geoprocessing.TotalActive,
                GpQueueBreakdown = gpBreakdown,
                AlertPending = snapshot.AlertDispatch.PendingCount,
                AlertDeadLettered = snapshot.AlertDispatch.DeadLetteredCount,
                DbPoolUtilization = snapshot.Database.ConnectionPoolUtilization,
                DbActiveConnections = snapshot.Database.ActiveConnections,
                CacheHitRatio = snapshot.Database.CacheHitRatio,
                ErrorRate = snapshot.Database.ErrorRate,
            },
        };
    }

    internal static List<OpsHealthLatencyPoint> BuildLatencyPoints(ServingLatencySnapshot local)
    {
        var latency = new List<OpsHealthLatencyPoint>(local.Protocols.Count);
        foreach (var protocol in local.Protocols)
        {
            latency.Add(new OpsHealthLatencyPoint
            {
                Protocol = protocol.Protocol,
                RequestCount = protocol.RequestCount,
                ErrorCount = protocol.ErrorCount,
                P50Ms = protocol.P50Ms,
                P95Ms = protocol.P95Ms,
                P99Ms = protocol.P99Ms,
                MaxMs = protocol.MaxMs,
                Distribution = protocol.Distribution,
            });
        }

        return latency;
    }

    private void RaiseFlushed(OpsHealthSnapshotResponse snapshot)
    {
        try
        {
            _flushSignal.Raise(snapshot);
        }
        // Intentionally generic: this signals best-effort realtime subscribers after a
        // flush. A misbehaving subscriber must not break the background sampler loop.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FlushSubscriberFailed(_logger, ex);
        }
    }

    [LoggerMessage(EventId = 7460, Level = LogLevel.Warning, Message = "Ops-health rollup flush failed; degrading to snapshot-only for this interval.")]
    private static partial void FlushFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7461, Level = LogLevel.Warning, Message = "Ops-health rollup flush subscriber threw.")]
    private static partial void FlushSubscriberFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7462, Level = LogLevel.Debug, Message = "Ops-health rollup maintenance pruned {PrunedRows} rows.")]
    private static partial void MaintenanceCompleted(ILogger logger, int prunedRows);
}
