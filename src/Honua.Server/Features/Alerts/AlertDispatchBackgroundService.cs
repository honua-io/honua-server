// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal sealed partial class AlertDispatchBackgroundService : BackgroundService, IAlertDispatchHealth
{
    private static readonly TimeSpan UnentitledChannelRetryDelay = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly Dictionary<AlertChannelType, IAlertDeliverySink> _sinks;
    private readonly AlertOptions _options;
    private readonly AlertPipelineMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<AlertDispatchBackgroundService> _logger;

    private volatile bool _isRunning;
    private long _lastPollAtTicks;
    private volatile bool _storagePollFailing;
    private AlertDispatchObservation? _lastBacklogObservation;

    public AlertDispatchBackgroundService(
        IServiceScopeFactory scopeFactory,
        IEnumerable<IAlertDeliverySink> sinks,
        IOptions<AlertOptions> options,
        AlertPipelineMetrics metrics,
        ILogger<AlertDispatchBackgroundService> logger,
        TimeProvider? time = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _sinks = (sinks ?? throw new ArgumentNullException(nameof(sinks))).ToDictionary(static sink => sink.ChannelType);
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
    }

    public bool IsDispatcherRunning => _isRunning;

    // Ops notices are the deployment's own operational messages, so they deliver even while the
    // Preview customer-alert pipeline (Alerts:Enabled, forced off without alerts.geofence) is off.
    public bool IsDispatcherEnabled => _options.Enabled || _options.Ops.Enabled;

    public DateTimeOffset? LastPollAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastPollAtTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public AlertDispatchBacklog? LastBacklog => Volatile.Read(ref _lastBacklogObservation)?.Backlog;

    public DateTimeOffset? BacklogObservedAt => Volatile.Read(ref _lastBacklogObservation)?.ObservedAt;

    public AlertDispatchObservation? LastObservation => Volatile.Read(ref _lastBacklogObservation);

    public bool IsStoragePollFailing => _storagePollFailing;

    public async Task<AlertDispatchBacklog> RefreshBacklogAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dispatchStore = scope.ServiceProvider.GetRequiredService<IAlertDispatchStore>();
        return await CaptureBacklogAsync(dispatchStore, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsDispatcherEnabled)
        {
            LogDisabled(_logger);
            return;
        }

        _isRunning = true;
        var lastBacklogRefresh = DateTimeOffset.MinValue;
        var lastRetentionSweep = DateTimeOffset.MinValue;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var now = _time.GetUtcNow();
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var services = new DispatchServices(scope.ServiceProvider);
                    var dispatchStore = services.DispatchStore;

                    // Readiness measures whether the dispatcher loop is alive, not whether an
                    // arbitrary remote webhook is responsive. Stamp before claiming/dispatching
                    // the batch so a slow or black-holed sink cannot make every replica appear
                    // dead while the loop is still making progress.
                    Interlocked.Exchange(ref _lastPollAtTicks, now.UtcTicks);

                    var batch = await dispatchStore
                        .ClaimPendingAsync(_options.Dispatch.ClaimBatchSize, now, stoppingToken)
                        .ConfigureAwait(false);

                    await ProcessBatchWithLeaseRenewalAsync(services, batch, stoppingToken).ConfigureAwait(false);

                    // The backlog count is a full outbox aggregate; recompute it after a
                    // non-empty batch (state changed) or at most once per refresh interval
                    // instead of on every idle poll.
                    if (batch.Count > 0 || now - lastBacklogRefresh >= _options.Dispatch.BacklogRefreshInterval)
                    {
                        await CaptureBacklogAsync(dispatchStore, stoppingToken).ConfigureAwait(false);
                        lastBacklogRefresh = now;
                    }
                    else
                    {
                        _storagePollFailing = false;
                    }

                    // Periodically purge delivered rows past the retention window so the
                    // outbox stays bounded and backlog counts remain cheap.
                    if (now - lastRetentionSweep >= _options.Dispatch.RetentionSweepInterval)
                    {
                        await PurgeDeliveredAsync(dispatchStore, now, stoppingToken).ConfigureAwait(false);
                        lastRetentionSweep = now;
                    }

                    if (batch.Count == 0)
                    {
                        await Task.Delay(_options.Dispatch.IdleDelay, stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Intentionally generic: this is a long-running background dispatch
                    // loop. A single failed iteration must not kill the host's background
                    // service; log, back off, and keep polling.
                    _storagePollFailing = true;
                    LogLoopFailed(_logger, ex);
                    await Task.Delay(_options.Dispatch.IdleDelay, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _isRunning = false;
        }
    }

    private async Task<AlertDispatchBacklog> CaptureBacklogAsync(
        IAlertDispatchStore dispatchStore,
        CancellationToken cancellationToken)
    {
        var backlog = await dispatchStore.GetBacklogAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _lastBacklogObservation, new AlertDispatchObservation(backlog, _time.GetUtcNow()));
        _storagePollFailing = false;
        _metrics.RecordBacklog(backlog.PendingCount, backlog.DeadLetteredCount);
        return backlog;
    }

    private async Task PurgeDeliveredAsync(
        IAlertDispatchStore dispatchStore,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var retention = _options.Dispatch.DeliveredRetention;
        if (retention <= TimeSpan.Zero)
        {
            return;
        }

        var cutoff = now - retention;
        var deleted = await dispatchStore
            .PurgeDeliveredAsync(cutoff, _options.Dispatch.RetentionBatchSize, cancellationToken)
            .ConfigureAwait(false);
        if (deleted > 0)
        {
            LogDeliveredPurged(_logger, deleted);
        }
    }

    private async Task ProcessBatchWithLeaseRenewalAsync(
        DispatchServices services,
        IReadOnlyList<AlertDispatchItem> batch,
        CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            return;
        }

        var claims = batch.Select(static item => new AlertDispatchClaim(item.DispatchId, item.ClaimToken)).ToArray();
        using var renewalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewalTask = RenewClaimsLoopAsync(services.DispatchStore, claims, renewalCts.Token);
        try
        {
            foreach (var item in batch)
            {
                Interlocked.Exchange(ref _lastPollAtTicks, _time.GetUtcNow().UtcTicks);
                await ProcessItemAsync(services, item, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await renewalCts.CancelAsync().ConfigureAwait(false);
            await renewalTask.ConfigureAwait(false);
        }
    }

    private async Task RenewClaimsLoopAsync(
        IAlertDispatchStore dispatchStore,
        IReadOnlyCollection<AlertDispatchClaim> claims,
        CancellationToken cancellationToken)
    {
        var interval = _options.Dispatch.ClaimLeaseRenewalInterval;
        if (interval <= TimeSpan.Zero)
        {
            return;
        }

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await dispatchStore.RenewClaimsAsync(claims, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal end of batch.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogLoopFailed(_logger, ex);
        }
    }

    private readonly record struct DeliveryTarget(
        IAlertDeliverySink Sink,
        AlertDispatchItem Item,
        AlertEventEnvelope Event);

    private async Task<AlertDeliveryResult> DeliverWithTimeoutAsync(
        DeliveryTarget target,
        CancellationToken cancellationToken)
    {
        var timeout = _options.Dispatch.DeliveryTimeout;
        using var deliveryCts = timeout > TimeSpan.Zero
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        deliveryCts?.CancelAfter(timeout);

        try
        {
            return await target.Sink.DeliverAsync(target.Item, target.Event, deliveryCts?.Token ?? cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (deliveryCts is { IsCancellationRequested: true })
        {
            return TransientFailure("Alert delivery timed out.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFailed(_logger, target.Item.DispatchId, target.Item.ChannelType, exhausted: false, ex.GetType().Name);
            return TransientFailure("Alert delivery failed unexpectedly.");
        }
    }

    private static AlertDeliveryResult TransientFailure(string error)
        => new() { Succeeded = false, Retryable = true, Error = error };

    private async Task ProcessItemAsync(
        DispatchServices services,
        AlertDispatchItem item,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var dispatchStore = services.DispatchStore;

        if (!_sinks.TryGetValue(item.ChannelType, out var sink))
        {
            var deadLettered = await dispatchStore
                .MarkFailedAsync(item.DispatchId, item.ClaimToken, now, now, deadLetter: true, "No delivery sink registered.", cancellationToken)
                .ConfigureAwait(false);
            if (!deadLettered)
            {
                return;
            }

            _metrics.RecordDeliveryFailed(item.ChannelType, deadLettered: true, latencyMs: 0);
            services.DeliveryHealth?.RecordFailure(item.ChannelType, now, "No delivery sink registered.");
            return;
        }

        var alertEvent = await services.EventStore.GetAsync(item.EventId, cancellationToken).ConfigureAwait(false);
        if (alertEvent is null)
        {
            var deadLettered = await dispatchStore
                .MarkFailedAsync(item.DispatchId, item.ClaimToken, now, now, deadLetter: true, "Alert event not found.", cancellationToken)
                .ConfigureAwait(false);
            if (!deadLettered)
            {
                return;
            }

            _metrics.RecordDeliveryFailed(item.ChannelType, deadLettered: true, latencyMs: 0);
            services.DeliveryHealth?.RecordFailure(item.ChannelType, now, "No delivery sink registered.");
            return;
        }

        if (IsUndeliverableCustomerAlert(services.EditionPolicy, item, alertEvent))
        {
            var entitlementRetryAt = now.Add(UnentitledChannelRetryDelay);
            var rescheduled = await dispatchStore
                .RescheduleAsync(item.DispatchId, item.ClaimToken, entitlementRetryAt, cancellationToken)
                .ConfigureAwait(false);
            if (rescheduled)
            {
                LogChannelUnentitled(_logger, item.DispatchId, item.ChannelType, entitlementRetryAt);
            }

            return;
        }

        // Operator suppression: an event an operator suppressed must NOT deliver notifications
        // while the suppression window is open (the event itself stays recorded). The dispatch is
        // deferred to the suppression expiry — never dead-lettered — so a still-active incident can
        // still notify once the window ends. Without this check the suppress action had no effect on
        // delivery at all.
        var lifecycle = await services.LifecycleStore.GetAsync(item.EventId, cancellationToken).ConfigureAwait(false);
        if (lifecycle?.SuppressedUntil is { } suppressedUntil && suppressedUntil > now)
        {
            var rescheduled = await dispatchStore.RescheduleAsync(item.DispatchId, item.ClaimToken, suppressedUntil, cancellationToken).ConfigureAwait(false);
            if (!rescheduled)
            {
                return;
            }

            _metrics.RecordDeliverySuppressed(item.ChannelType);
            LogSuppressed(_logger, item.DispatchId, item.ChannelType, suppressedUntil);
            return;
        }

        var admission = await AdmitForChannelAsync(services, item, cancellationToken).ConfigureAwait(false);
        if (admission == AlertCircuitAdmission.Denied)
        {
            return;
        }

        var startTimestamp = AlertPipelineMetrics.StartTimestamp();
        var result = await DeliverWithTimeoutAsync(new DeliveryTarget(sink, item, alertEvent), cancellationToken)
            .ConfigureAwait(false);
        var elapsedMs = AlertPipelineMetrics.ElapsedMilliseconds(startTimestamp);

        if (result.Succeeded)
        {
            var delivered = await dispatchStore.MarkDeliveredAsync(item.DispatchId, item.ClaimToken, now, cancellationToken).ConfigureAwait(false);
            if (!delivered)
            {
                return;
            }

            await services.CircuitBreaker.RecordSuccessAsync(item.ChannelType, admission, cancellationToken).ConfigureAwait(false);
            _metrics.RecordDeliverySucceeded(item.ChannelType, elapsedMs);
            services.DeliveryHealth?.RecordSuccess(item.ChannelType, now);
            LogDelivered(_logger, item.DispatchId, item.ChannelType);
            return;
        }

        var nextAttempt = AlertDispatchRetryPolicy.ComputeNextAttempt(item.Attempts + 1, now, _options.Dispatch);
        var exhausted = item.Attempts + 1 >= item.MaxAttempts || !result.Retryable;

        var recorded = exhausted
            ? await DeadLetterAsync(services, DeadLetterOf(item, now, result.Error), cancellationToken).ConfigureAwait(false)
            : await dispatchStore
                .MarkFailedAsync(item.DispatchId, item.ClaimToken, now, nextAttempt, deadLetter: false, result.Error, cancellationToken)
                .ConfigureAwait(false);
        if (!recorded)
        {
            return;
        }

        _metrics.RecordDeliveryFailed(item.ChannelType, exhausted, elapsedMs);
        services.DeliveryHealth?.RecordFailure(item.ChannelType, now, result.Error);
        LogFailed(_logger, item.DispatchId, item.ChannelType, exhausted, result.Error ?? "Delivery failed.");
    }

    // Per-channel delivery circuit breaker: when a channel is persistently failing, defer
    // (reschedule, retry budget untouched) instead of driving the row through the full
    // retry→dead-letter cycle, so a dead channel produces bounded dead-letter volume. A single
    // half-open probe is admitted after the cooldown so recovery is detected.
    //
    // Per-channel notification rate cap: enforced BEFORE the sink call. A capped
    // dispatch is rescheduled (retry budget untouched, never dead-lettered) so a
    // burst is smoothed rather than dropped. The cap is checked before the probe is
    // claimed, so a capped dispatch cannot spend the half-open probe.
    private async Task<AlertCircuitAdmission> AdmitForChannelAsync(
        DispatchServices services,
        AlertDispatchItem item,
        CancellationToken cancellationToken)
    {
        var breaker = services.CircuitBreaker;
        if (await breaker.IsOpenAsync(item.ChannelType, cancellationToken).ConfigureAwait(false))
        {
            await DeferForOpenCircuitAsync(services, item, cancellationToken).ConfigureAwait(false);
            return AlertCircuitAdmission.Denied;
        }

        if (!await services.RateLimiter.TryAcquireAsync(item.ChannelType, cancellationToken).ConfigureAwait(false))
        {
            await DeferForRateCapAsync(services, item, cancellationToken).ConfigureAwait(false);
            return AlertCircuitAdmission.Denied;
        }

        var admission = await breaker.AdmitDeliveryAsync(item.ChannelType, cancellationToken).ConfigureAwait(false);
        if (admission == AlertCircuitAdmission.Denied)
        {
            await DeferForOpenCircuitAsync(services, item, cancellationToken).ConfigureAwait(false);
        }

        return admission;
    }

    private async Task DeferForOpenCircuitAsync(DispatchServices services, AlertDispatchItem item, CancellationToken cancellationToken)
    {
        var probeAt = await services.CircuitBreaker.NextProbeAtAsync(item.ChannelType, cancellationToken).ConfigureAwait(false);
        if (await services.DispatchStore.RescheduleAsync(item.DispatchId, item.ClaimToken, probeAt, cancellationToken).ConfigureAwait(false))
        {
            _metrics.RecordDeliveryCircuitDeferred(item.ChannelType);
            LogCircuitDeferred(_logger, item.DispatchId, item.ChannelType, probeAt);
        }
    }

    private async Task DeferForRateCapAsync(DispatchServices services, AlertDispatchItem item, CancellationToken cancellationToken)
    {
        var retryAt = AlertDispatchRetryPolicy.ComputeNextAttempt(1, _time.GetUtcNow(), _options.Dispatch);
        if (await services.DispatchStore.RescheduleAsync(item.DispatchId, item.ClaimToken, retryAt, cancellationToken).ConfigureAwait(false))
        {
            _metrics.RecordDeliveryRateCapped(item.ChannelType);
            LogRateCapped(_logger, item.DispatchId, item.ChannelType, _options.Dispatch.MaxNotificationsPerMinutePerChannel);
        }
    }

    // Resolved per batch so the entitlement is read LIVE: a dispatch queued while
    // its channel was entitled can sit in the outbox across a license expiry —
    // suppressed, retrying, or dead-lettered and revived — and the admission-time
    // check in AlertPipeline.GetDeliverableChannels cannot see that.
    private static AlertDeadLetter DeadLetterOf(AlertDispatchItem item, DateTimeOffset attemptedAt, string? error) => new()
    {
        DispatchId = item.DispatchId,
        ClaimToken = item.ClaimToken,
        Channel = item.ChannelType,
        AttemptedAt = attemptedAt,
        ErrorMessage = error,
    };

    // The dead-letter counts toward its channel's circuit in the same statement; false when the claim was lost.
    private async Task<bool> DeadLetterAsync(DispatchServices services, AlertDeadLetter deadLetter, CancellationToken cancellationToken)
    {
        var counted = deadLetter with { CircuitTrip = services.CircuitBreaker.DeadLetterTrip(deadLetter.Channel) };
        var outcome = await services.DispatchStore.DeadLetterAsync(counted, cancellationToken).ConfigureAwait(false);
        if (outcome == AlertDeadLetterOutcome.CircuitOpened)
        {
            LogChannelCircuitOpened(_logger, deadLetter.Channel, _options.Dispatch.CircuitBreakerCooldown);
        }

        return outcome != AlertDeadLetterOutcome.ClaimLost;
    }

    private sealed class DispatchServices(IServiceProvider provider)
    {
        public IAlertDispatchStore DispatchStore { get; } = provider.GetRequiredService<IAlertDispatchStore>();

        public IAlertEventStore EventStore { get; } = provider.GetRequiredService<IAlertEventStore>();

        public IAlertLifecycleStore LifecycleStore { get; } = provider.GetRequiredService<IAlertLifecycleStore>();

        public IAlertEditionPolicy? EditionPolicy { get; } = provider.GetService<IAlertEditionPolicy>();

        public IAlertDeliveryHealthTracker? DeliveryHealth { get; } = provider.GetService<IAlertDeliveryHealthTracker>();

        public AlertChannelCircuitBreaker CircuitBreaker { get; } = provider.GetRequiredService<AlertChannelCircuitBreaker>();

        public AlertNotificationRateLimiter RateLimiter { get; } = provider.GetRequiredService<AlertNotificationRateLimiter>();
    }

    // Re-check the channel entitlement immediately before the sink call. Admission gated it
    // when the row was written, but delivery can happen much later, so an expired license
    // would otherwise keep sending on a paid channel.
    //
    // DEFERRED, not dead-lettered. The earlier reasoning - "retrying cannot make an
    // unentitled channel deliverable" - was wrong: entitlement is live state, and applying a
    // renewed or replaced license changes the answer on the very next pass. Dead-lettering
    // moved every queued dispatch permanently out of automatic processing over a lapse that
    // may last minutes, requiring an operator to find and redrive them, and even a single
    // dead-lettered row trips the default unhealthy threshold. Rescheduling follows the
    // rate-limit and circuit-breaker paths, which likewise defer on conditions that clear on
    // their own, and it does NOT consume the retry budget.
    //
    // Ops-source dispatches are exempt: they are the deployment's notices to its own operator,
    // not the alerting product, so Community and Pro installs can reach the operator on any
    // configured channel. Customer alerts still wait while the Preview pipeline is off.
    private bool IsUndeliverableCustomerAlert(
        IAlertEditionPolicy? editionPolicy,
        AlertDispatchItem item,
        AlertEventEnvelope alertEvent)
        => alertEvent.Source != AlertEventSources.Ops
            && (!_options.Enabled || (editionPolicy is not null && !editionPolicy.IsChannelAllowed(item.ChannelType)));

    [LoggerMessage(EventId = 9420, Level = LogLevel.Information, Message = "Alert dispatcher is disabled.")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 9421, Level = LogLevel.Debug, Message = "Alert dispatch delivered for dispatch {DispatchId} using {ChannelType}.")]
    private static partial void LogDelivered(ILogger logger, long dispatchId, AlertChannelType channelType);

    [LoggerMessage(EventId = 9422, Level = LogLevel.Warning, Message = "Alert dispatch failed for dispatch {DispatchId} using {ChannelType}. Exhausted={Exhausted}. Error={Error}.")]
    private static partial void LogFailed(ILogger logger, long dispatchId, AlertChannelType channelType, bool exhausted, string error);

    [LoggerMessage(EventId = 9423, Level = LogLevel.Warning, Message = "Alert dispatch loop failed.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 9424, Level = LogLevel.Information, Message = "Alert dispatch {DispatchId} for {ChannelType} deferred by the per-channel notification rate cap ({MaxPerMinute}/min).")]
    private static partial void LogRateCapped(ILogger logger, long dispatchId, AlertChannelType channelType, int maxPerMinute);

    [LoggerMessage(EventId = 9425, Level = LogLevel.Debug, Message = "Purged {DeletedCount} delivered alert-dispatch rows past the retention window.")]
    private static partial void LogDeliveredPurged(ILogger logger, int deletedCount);

    [LoggerMessage(EventId = 9426, Level = LogLevel.Debug, Message = "Alert dispatch {DispatchId} for {ChannelType} deferred until {SuppressedUntil:O} because its event is operator-suppressed.")]
    private static partial void LogSuppressed(ILogger logger, long dispatchId, AlertChannelType channelType, DateTimeOffset suppressedUntil);

    [LoggerMessage(EventId = 9427, Level = LogLevel.Debug, Message = "Alert dispatch {DispatchId} for {ChannelType} deferred until {DeferUntil:O} because the per-channel delivery circuit breaker is open.")]
    private static partial void LogCircuitDeferred(ILogger logger, long dispatchId, AlertChannelType channelType, DateTimeOffset deferUntil);

    [LoggerMessage(EventId = 9429, Level = LogLevel.Warning, Message = "Alert dispatch {DispatchId} for {ChannelType} deferred until {RetryAt:O} because customer alerts are disabled or the channel is not permitted by the active license or configured alert edition.")]
    private static partial void LogChannelUnentitled(ILogger logger, long dispatchId, AlertChannelType channelType, DateTimeOffset retryAt);

    [LoggerMessage(EventId = 9428, Level = LogLevel.Warning, Message = "Alert delivery circuit breaker opened for channel {ChannelType} after repeated dead-letters; deliveries on this channel are deferred for {Cooldown}.")]
    private static partial void LogChannelCircuitOpened(ILogger logger, AlertChannelType channelType, TimeSpan cooldown);
}
