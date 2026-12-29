// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Infrastructure.AuditLog;

// A failed verification pass is logged and swallowed so it cannot crash the host, and the previous signal is kept.
internal sealed partial class AuditChainVerificationBackgroundService : BackgroundService, IAuditChainIntegritySignal
{
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMinutes(1);

    private static long _chainBrokenGauge;

    static AuditChainVerificationBackgroundService()
    {
        HonuaTelemetry.Meter.CreateObservableGauge(
            "honua.audit.chain_broken",
            static () => Interlocked.Read(ref _chainBrokenGauge),
            unit: "{state}",
            description: "1 when the most recent scheduled audit hash-chain verification found a broken link; else 0.");
    }

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AuditChainVerificationOptions _options;
    private readonly ILogger<AuditChainVerificationBackgroundService> _logger;

    private volatile AuditIntegrityReport? _lastReport;
    private long _lastVerifiedAtTicks;
    private int _consecutiveFailures;

    public AuditChainVerificationBackgroundService(
        IServiceScopeFactory scopeFactory,
        IOptions<AuditChainVerificationOptions> options,
        ILogger<AuditChainVerificationBackgroundService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    internal TimeSpan VerificationInterval => _options.Interval;

    public bool HasVerified => Interlocked.Read(ref _lastVerifiedAtTicks) != 0;

    public DateTimeOffset? LastVerifiedAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastVerifiedAtTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public bool IsChainBroken => _lastReport is { Verified: false };

    public AuditIntegrityReport? LastReport => _lastReport;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        UseAnchorPublisher(static publisher => publisher.ReportConfiguration());
        if (!_options.Enabled)
        {
            LogDisabled(_logger);
            return;
        }

        if (!CanVerify())
        {
            return;
        }

        LogStarted(_logger, _options.Interval);
        UseAnchorPublisher(static publisher => publisher.ExpectHead());

        try
        {
            await Task.Delay(_options.InitialDelay, Clock, stoppingToken).ConfigureAwait(false);
            await VerifyOnScheduleAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on host shutdown.
        }
    }

    // An outage at startup is retried soon, then less and less often because every pass reads the whole chain.
    internal async Task VerifyOnScheduleAsync(CancellationToken stoppingToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.Interval, TimeSpan.Zero);
        var retryDelay = FirstRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            await VerifyOnceAsync(stoppingToken).ConfigureAwait(false);
            var delay = _options.Interval;
            if (retryDelay < delay && AwaitsFirstResult())
            {
                delay = retryDelay;
                retryDelay *= 2;
            }

            await Task.Delay(delay, Clock, stoppingToken).ConfigureAwait(false);
        }
    }

    private bool AwaitsFirstResult()
    {
        var awaitsHead = false;
        UseAnchorPublisher(publisher => awaitsHead = publisher.AwaitsHead);
        return !HasVerified || (awaitsHead && !IsChainBroken);
    }

    // Only a host with a Postgres audit log has a verifier. Constructing one can fail, so that is left to the pass.
    private bool CanVerify()
    {
        using var scope = _scopeFactory.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IAuditLogIntegrityVerifier));
    }

    private void UseAnchorPublisher(Action<AuditChainAnchorPublisher> use)
    {
        using var scope = _scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetService<AuditChainAnchorPublisher>() is { } publisher)
        {
            use(publisher);
        }
    }

    internal async Task VerifyOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var verifier = scope.ServiceProvider.GetService<IAuditLogIntegrityVerifier>();
            if (verifier is null)
            {
                // No database-backed verifier in this host (e.g. non-Postgres / test compositions);
                // nothing to verify.
                return;
            }

            var report = await verifier.VerifyAsync(stoppingToken).ConfigureAwait(false);
            Publish(report);
            if (scope.ServiceProvider.GetService<AuditChainAnchorPublisher>() is { } anchorPublisher)
            {
                await anchorPublisher.PublishAsync(report, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a long-running background verification loop. A
        // single failed pass (e.g. a transient database error) must not crash the host;
        // retain the prior good/broken signal and retry on the next pass.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _consecutiveFailures);
            LogVerificationFailed(_logger, ex);
        }
    }

    internal void Publish(AuditIntegrityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        _lastReport = report;
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        Interlocked.Exchange(ref _lastVerifiedAtTicks, Clock.GetUtcNow().UtcTicks);

        // Intentional shared static state: _chainBrokenGauge backs the OpenTelemetry observable
        // gauge registered in the static constructor above, whose callback is a static lambda
        // and therefore can only read a static field. This background service is registered as
        // a singleton (one instance drives verification), so writing it from this instance
        // method is safe; Interlocked keeps the write/read atomic for the gauge callback.
        if (report.Verified)
        {
            SetChainBrokenGauge(isBroken: false);
            LogVerified(_logger, report.RowsChecked, report.UnhashedRows);
            return;
        }

        SetChainBrokenGauge(isBroken: true);
        LogChainBroken(
            _logger,
            report.FirstBrokenAuditId ?? -1,
            report.RowsChecked,
            report.FailureReason ?? "unknown");
    }

    private static void SetChainBrokenGauge(bool isBroken)
    {
        Interlocked.Exchange(ref _chainBrokenGauge, isBroken ? 1 : 0);
    }

    [LoggerMessage(EventId = 7330, Level = LogLevel.Information, Message = "Scheduled audit hash-chain verification is disabled.")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 7331, Level = LogLevel.Information, Message = "Scheduled audit hash-chain verification enabled (interval {Interval}).")]
    private static partial void LogStarted(ILogger logger, TimeSpan interval);

    [LoggerMessage(EventId = 7332, Level = LogLevel.Debug, Message = "Audit hash-chain verified: {RowsChecked} row(s) checked, {UnhashedRows} unhashed.")]
    private static partial void LogVerified(ILogger logger, long rowsChecked, long unhashedRows);

    [LoggerMessage(
        EventId = 7333,
        Level = LogLevel.Critical,
        Message = "Audit hash-chain integrity FAILED: first broken link at audit_id {FirstBrokenAuditId} after {RowsChecked} row(s). Reason: {FailureReason}. The append-only audit trail may have been tampered with.")]
    private static partial void LogChainBroken(ILogger logger, long firstBrokenAuditId, long rowsChecked, string failureReason);

    [LoggerMessage(EventId = 7334, Level = LogLevel.Warning, Message = "Scheduled audit hash-chain verification pass failed; retaining the previous result; the next pass verifies it again.")]
    private static partial void LogVerificationFailed(ILogger logger, Exception exception);
}
