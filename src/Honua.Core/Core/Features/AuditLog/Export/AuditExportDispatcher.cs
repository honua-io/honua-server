// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.AuditLog.Export;

public sealed record AuditExportDispatcherOptions
{
    public int MaxRetries { get; set; } = 3;

    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromMilliseconds(200);

    public double BackoffMultiplier { get; set; } = 2.0;
}

// A residency violation is never retried; the batch is dead-lettered and the violation is not thrown.
public sealed partial class AuditExportDispatcher
{
    private const string DeliveryFailed = "Audit sink delivery failed.";

    private readonly AuditExportDispatcherOptions _options;
    private readonly InMemoryAuditDeadLetterStore _deadLetterStore;
    private readonly ILogger<AuditExportDispatcher> _logger;
    private readonly AuditResidencyGuard? _residencyGuard;

    public AuditExportDispatcher(
        AuditExportDispatcherOptions options,
        InMemoryAuditDeadLetterStore deadLetterStore,
        ILogger<AuditExportDispatcher> logger,
        AuditResidencyGuard? residencyGuard = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(deadLetterStore);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _deadLetterStore = deadLetterStore;
        _logger = logger;
        _residencyGuard = residencyGuard;
    }

    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    public async Task<AuditSinkResult> DispatchAsync(
        IAuditSink sink,
        IReadOnlyList<AuditEvent> events,
        CancellationToken ct)
    {
        var result = await SendAsync(sink, events, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var error = result.Error ?? DeliveryFailed;
            LogDeadLettered(sink.SinkType, events.Count, error);
            await _deadLetterStore.StoreAsync(events, sink.SinkType, error, ct).ConfigureAwait(false);
        }

        return result;
    }

    // For events kept elsewhere: applies residency and retries, and leaves a failed batch to the caller.
    public async Task<AuditSinkResult> SendAsync(
        IAuditSink sink,
        IReadOnlyList<AuditEvent> events,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(events);

        if (events.Count == 0)
        {
            return AuditSinkResult.Success();
        }

        // 1. Residency first — a violation is never retried and never thrown out.
        if (_residencyGuard is not null && !_residencyGuard.IsAllowed(sink.Region))
        {
            var residencyError =
                $"Sink region '{sink.Region ?? "(none)"}' violates the configured data-residency allow-list.";
            LogResidencyViolation(sink.SinkType, sink.Region ?? "(none)", events.Count);
            return AuditSinkResult.PermanentFailure(residencyError);
        }

        // 2. Send with retry on retryable failures.
        AuditSinkResult result;
        var attempt = 0;
        while (true)
        {
            try
            {
                result = await sink.SendAsync(events, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Sink contract is non-throwing; defensively treat an escaped
                // exception (including internal sink timeouts) as a transient
                // failure so it follows the retry path.
                LogSinkThrew(sink.SinkType, ex);
                result = AuditSinkResult.TransientFailure(DeliveryFailed);
            }

            if (result.Succeeded)
            {
                if (attempt > 0)
                {
                    LogRecoveredAfterRetry(sink.SinkType, attempt);
                }

                return result;
            }

            // 3a. Permanent failure: no further retries.
            if (!result.Retryable)
            {
                break;
            }

            // 3b. Retryable, but the retries are exhausted.
            if (attempt >= _options.MaxRetries)
            {
                break;
            }

            var delay = ComputeDelay(attempt);
            LogTransientRetry(sink.SinkType, attempt + 1, _options.MaxRetries, result.Error ?? "(none)");
            attempt++;
            await DelayAsync(delay, ct).ConfigureAwait(false);
        }

        return result.Retryable ? AuditSinkResult.PermanentFailure(result.Error ?? DeliveryFailed) : result;
    }

    private TimeSpan ComputeDelay(int attempt)
    {
        var multiplier = Math.Pow(_options.BackoffMultiplier, attempt);
        var ticks = _options.BaseDelay.Ticks * multiplier;
        if (ticks <= 0 || double.IsNaN(ticks) || double.IsInfinity(ticks))
        {
            return TimeSpan.Zero;
        }

        // Clamp to a sane ceiling so a misconfigured multiplier cannot overflow.
        var clamped = Math.Min(ticks, TimeSpan.FromMinutes(5).Ticks);
        return TimeSpan.FromTicks((long)clamped);
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "Audit export to sink {SinkType} failed transiently (attempt {Attempt}/{MaxRetries}): {Error}")]
    partial void LogTransientRetry(string sinkType, int attempt, int maxRetries, string error);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Information,
        Message = "Audit export to sink {SinkType} recovered after {Attempts} retr(y/ies).")]
    partial void LogRecoveredAfterRetry(string sinkType, int attempts);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Error,
        Message = "Audit export to sink {SinkType} dead-lettered {EventCount} event(s): {Error}")]
    partial void LogDeadLettered(string sinkType, int eventCount, string error);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Error,
        Message = "Audit export to sink {SinkType} blocked by data residency (region {Region}); {EventCount} event(s) not sent.")]
    partial void LogResidencyViolation(string sinkType, string region, int eventCount);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Warning,
        Message = "Audit export sink {SinkType} threw an unexpected exception; treating as a transient failure.")]
    partial void LogSinkThrew(string sinkType, Exception exception);
}
