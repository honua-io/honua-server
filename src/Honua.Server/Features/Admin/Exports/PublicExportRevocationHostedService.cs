// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.SharedCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.Exports;

internal sealed record PublicExportRevocationRequest(string PublicationId, string Reason, string ChangeId);

internal sealed record PublicExportRevocationDependencies
{
    public required IPublicExportStateStore StateStore { get; init; }
    public required PublicExportEligibility Eligibility { get; init; }
    public required IMetadataV2GraphProvider GraphProvider { get; init; }
    public required CdnInvalidationService CdnInvalidation { get; init; }
    public required IPublicExportOpsNotifier OpsNotifier { get; init; }
    public required IConfiguration Configuration { get; init; }
    public required PublicExportSweepRequest SweepRequest { get; init; }
    public IPublicPublicationDestination? Destination { get; init; }
    public ICdnInvalidationStatusReader? StatusReader { get; init; }
    public IHttpContextAccessor? HttpContextAccessor { get; init; }
    public ICloudFileStorage? PrivateStorage { get; init; }
    public IOptions<CloudStorageOptions>? PrivateStorageOptions { get; init; }
}

// Resumes non-terminal public export revocations and periodically re-evaluates promoted exports.
internal sealed partial class PublicExportRevocationHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<PublicExportRevocationHostedService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan EligibilitySweepInterval = TimeSpan.FromMinutes(5);
    internal const int PersistentPolicyFailureEscalationThreshold = 3;
    internal const int SweepsBetweenEscalations = 12;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private DateTimeOffset? _nextEligibilitySweepAt;
    private int _consecutivePolicyVerificationFailures;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            var keepRunning = await RunCycleAsync(stoppingToken).ConfigureAwait(false);
            if (!keepRunning)
            {
                return;
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task<bool> RunCycleAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<IPublicPublicationDestination>() is null)
            {
                return false;
            }

            var revocation = scope.ServiceProvider.GetService<PublicExportRevocationService>();
            if (revocation is null)
            {
                return true;
            }

            var sweep = await TrySweepEligibilityAsync(revocation, stoppingToken).ConfigureAwait(false);
            await revocation.ResumePendingAsync(stoppingToken).ConfigureAwait(false);
            if (sweep is { UnconfirmedCanaries.Count: > 0 } &&
                scope.ServiceProvider.GetService<PublicExportCanaryVerifier>() is { } canaryVerifier)
            {
                await TryRecheckCanariesAsync(canaryVerifier, sweep.UnconfirmedCanaries, stoppingToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            LogRevocationSweepFailed(logger, exception);
            return true;
        }
    }

    private async Task<PublicExportEligibilitySweepResult?> TrySweepEligibilityAsync(
        PublicExportRevocationService revocation,
        CancellationToken stoppingToken)
    {
        if (revocation.TryTakeSweepRequest())
        {
            _nextEligibilitySweepAt = null;
        }

        if (_nextEligibilitySweepAt is { } next && _timeProvider.GetUtcNow() < next)
        {
            return null;
        }

        try
        {
            var result = await revocation.SweepEligibilityAsync(stoppingToken).ConfigureAwait(false);
            TrackPolicyVerification(result);
            _nextEligibilitySweepAt = _timeProvider.GetUtcNow() + DelayUntilNextSweep(_consecutivePolicyVerificationFailures);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogEligibilitySweepFailed(logger, exception);
            return null;
        }
    }

    private void TrackPolicyVerification(PublicExportEligibilitySweepResult result)
    {
        if (result.UnverifiedExportCount == 0)
        {
            _consecutivePolicyVerificationFailures = 0;
            return;
        }

        _consecutivePolicyVerificationFailures++;
        var failuresPastThreshold = _consecutivePolicyVerificationFailures - PersistentPolicyFailureEscalationThreshold;
        if (failuresPastThreshold >= 0 && failuresPastThreshold % SweepsBetweenEscalations == 0)
        {
            LogPersistentPolicyVerificationFailure(
                logger,
                result.UnverifiedExportCount,
                _consecutivePolicyVerificationFailures,
                result.PolicyVerificationFailure);
        }
    }

    // The first retry is the next tick; later ones back off to the normal interval and no further.
    internal static TimeSpan DelayUntilNextSweep(int consecutivePolicyVerificationFailures)
        => consecutivePolicyVerificationFailures switch
        {
            0 => EligibilitySweepInterval,
            1 => TimeSpan.Zero,
            var failures => TimeSpan.FromTicks(Math.Min(
                PublicExportRevocationService.NextBackoff(failures - 1).Ticks, EligibilitySweepInterval.Ticks))
        };

    private async Task TryRecheckCanariesAsync(
        PublicExportCanaryVerifier canaryVerifier,
        IReadOnlyList<PromotedExportRecord> unconfirmed,
        CancellationToken stoppingToken)
    {
        try
        {
            await canaryVerifier.RecheckAsync(unconfirmed, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogCanaryRecheckFailed(logger, exception);
        }
    }

    [LoggerMessage(EventId = 10344, Level = LogLevel.Warning,
        Message = "Public export revocation recovery sweep failed; pending revocations will retry on the next tick.")]
    private static partial void LogRevocationSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10343, Level = LogLevel.Warning,
        Message = "Public export eligibility sweep failed; re-evaluation will retry on the next tick.")]
    private static partial void LogEligibilitySweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10347, Level = LogLevel.Error,
        Message = "Public export eligibility sweep could not verify read policies for {UnverifiedCount} export(s) across {ConsecutiveFailures} consecutive attempts.")]
    private static partial void LogPersistentPolicyVerificationFailure(
        ILogger logger, int unverifiedCount, int consecutiveFailures, Exception? exception);

    [LoggerMessage(EventId = 10348, Level = LogLevel.Warning,
        Message = "Rechecking unreadable public exports failed; they will be checked again after the next eligibility sweep.")]
    private static partial void LogCanaryRecheckFailed(ILogger logger, Exception exception);
}
