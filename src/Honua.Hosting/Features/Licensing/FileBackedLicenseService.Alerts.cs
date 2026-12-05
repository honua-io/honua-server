// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Licensing;

internal sealed record LicenseServiceCollaborators
{
    public required ILogger<FileBackedLicenseService> Logger { get; init; }

    public IEnumerable<ILicenseContentSecretResolver>? SecretResolvers { get; init; }

    public TimeProvider? TimeProvider { get; init; }

    public ILicenseAlertNotifier? AlertNotifier { get; init; }

    public IOptionsMonitor<LicenseOptions>? OptionsMonitor { get; init; }
}

internal sealed partial class FileBackedLicenseService
{
    private readonly ILicenseAlertNotifier? _alertNotifier;
    private readonly IOptionsMonitor<LicenseOptions>? _optionsMonitor;
    private readonly HashSet<(string? LicenseId, DateTimeOffset? Expiry, int Hours)> _warningHours = [];

    internal FileBackedLicenseService(
        IOptions<LicenseOptions> options,
        ILicenseSignatureVerifier verifier,
        LicenseServiceCollaborators collaborators)
        : this(options, verifier, collaborators.Logger, collaborators.SecretResolvers, collaborators.TimeProvider)
    {
        _alertNotifier = collaborators.AlertNotifier;
        _optionsMonitor = collaborators.OptionsMonitor;
    }

    private List<LicenseAlertEvent>? EvaluateExpiryWarningsLocked(LicenseSnapshot snapshot, DateTimeOffset now)
    {
        if (_suppressExpiryWarnings ||
            snapshot.Edition == HonuaEdition.Community ||
            !snapshot.IsValid ||
            snapshot.ExpiresAt is null)
        {
            return null;
        }

        var remainingHours = (snapshot.ExpiresAt.Value - now).TotalHours;
        if (remainingHours <= 0)
        {
            return null;
        }

        var check = new ExpiryWarningCheck(snapshot, remainingHours, now);
        List<LicenseAlertEvent>? alerts = null;
        foreach (var thresholdHours in CurrentOptions.GetOrderedExpiryWarningLeadHours())
        {
            if (TryRecordExpiryWarningLocked(check, thresholdHours) is { } alert)
            {
                alerts ??= [];
                alerts.Add(alert);
            }
        }

        return alerts;
    }

    private LicenseAlertEvent? TryRecordExpiryWarningLocked(ExpiryWarningCheck check, int thresholdHours)
    {
        var snapshot = check.Snapshot;
        if (check.RemainingHours > thresholdHours ||
            !_warningHours.Add((snapshot.LicenseId, snapshot.ExpiresAt, thresholdHours)))
        {
            return null;
        }

        if (thresholdHours % 24 == 0)
        {
            LicenseRuntimeLog.ExpiryWarning(_logger, thresholdHours / 24, snapshot.ExpiresAt!.Value);
        }
        else
        {
            LicenseRuntimeLog.ExpiryWarningHours(_logger, thresholdHours, snapshot.ExpiresAt!.Value);
        }

        LicenseTelemetry.RecordExpiryWarning(snapshot.Edition, thresholdHours);
        return BuildAlertEvent(LicenseAlertKind.ExpiryWarning, snapshot, check.Now) with
        {
            ThresholdHours = thresholdHours,
        };
    }

    private static LicenseAlertEvent BuildAlertEvent(
        LicenseAlertKind kind,
        LicenseSnapshot snapshot,
        DateTimeOffset now)
        => new()
        {
            Kind = kind,
            Edition = snapshot.Edition,
            LicenseId = snapshot.LicenseId,
            ExpiresAt = snapshot.ExpiresAt,
            DaysUntilExpiry = ComputeDaysUntilExpiry(snapshot.ExpiresAt, now),
            GraceDeadline = snapshot.GraceDeadline,
            GraceReason = snapshot.GraceReason,
            LastVerifiedAt = snapshot.LastVerifiedAt,
            OccurredAt = now,
        };

    private void DispatchAlertIfPresent(LicenseAlertEvent? alert)
    {
        if (_alertNotifier is not null && alert is not null)
        {
            _ = DispatchAlertSafeAsync(alert);
        }
    }

    private void DispatchAlerts(List<LicenseAlertEvent>? alerts)
    {
        if (_alertNotifier is null || alerts is not { Count: > 0 })
        {
            return;
        }

        foreach (var alert in alerts)
        {
            _ = DispatchAlertSafeAsync(alert);
        }
    }

    private async Task DispatchAlertSafeAsync(LicenseAlertEvent alertEvent)
    {
        try
        {
            await _alertNotifier!.NotifyAsync(alertEvent, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Host shutdown interrupted an asynchronous alert dispatch.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LicenseRuntimeLog.LicenseAlertDispatchFailed(_logger, alertEvent.Kind.ToString(), ex.GetType().Name);
        }
    }

    private readonly record struct ExpiryWarningCheck(LicenseSnapshot Snapshot, double RemainingHours, DateTimeOffset Now);
}
