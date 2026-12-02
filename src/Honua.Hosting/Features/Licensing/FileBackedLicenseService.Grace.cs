// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Licensing;

internal sealed partial class FileBackedLicenseService
{
    private readonly ILicenseAlertNotifier? _alertNotifier;
    private readonly IOptionsMonitor<LicenseOptions>? _optionsMonitor;
    private readonly HashSet<(string? LicenseId, DateTimeOffset? Expiry, int Hours)> _warningHours = [];
    private LicenseSnapshot? _lastVerifiedSignedSnapshot;

    internal LicenseOptions CurrentOptions => _optionsMonitor?.CurrentValue ?? _options.Value;

    public bool InGracePeriod => GetSnapshot().InGracePeriod;

    public DateTimeOffset? GraceDeadline => GetSnapshot().GraceDeadline;

    internal static int? ComputeDaysUntilExpiry(DateTimeOffset? expiresAt, DateTimeOffset now)
        => expiresAt.HasValue
            ? (int)Math.Ceiling((expiresAt.Value - now).TotalDays)
            : null;

    private GraceFaultDisposition HandleTransientRevalidationFault(string reason)
    {
        List<LicenseAlertEvent>? pendingAlerts = null;
        GraceFaultDisposition disposition;

        lock (_runtimeLock)
        {
            disposition = EvaluateTransientFaultLocked(reason, ref pendingAlerts);
        }

        DispatchPendingAlerts(pendingAlerts);
        return disposition;
    }

    private GraceFaultDisposition EvaluateTransientFaultLocked(
        string reason,
        ref List<LicenseAlertEvent>? pendingAlerts)
    {
        if (_disposed || _lastVerifiedSignedSnapshot is null)
        {
            return GraceFaultDisposition.NotEligible;
        }

        var graceWindow = CurrentOptions.GetEffectiveGraceWindow();
        var now = _timeProvider.GetUtcNow();
        if (graceWindow <= TimeSpan.Zero || IsSignedLicenseExpired(_lastVerifiedSignedSnapshot, now))
        {
            return GraceFaultDisposition.NotEligible;
        }

        var transition = new GraceTransition(reason, ResolveGraceDeadlineLocked(graceWindow, now), now);
        if (now >= transition.Deadline)
        {
            return ExpireGraceOnFaultLocked(transition, ref pendingAlerts);
        }

        EnterOrMaintainGraceLocked(transition, ref pendingAlerts);
        return GraceFaultDisposition.EnteredOrMaintained;
    }

    private static bool IsSignedLicenseExpired(LicenseSnapshot snapshot, DateTimeOffset now)
        => snapshot.ExpiresAt is { } expiresAt && expiresAt <= now;

    private DateTimeOffset ResolveGraceDeadlineLocked(TimeSpan graceWindow, DateTimeOffset now)
    {
        if (_snapshot.InGracePeriod && _snapshot.GraceDeadline is { } existingDeadline)
        {
            return existingDeadline;
        }

        var verified = _lastVerifiedSignedSnapshot!;
        var anchor = verified.LastVerifiedAt ?? now;
        var candidate = anchor + graceWindow;
        return verified.ExpiresAt is { } signedExpiry && signedExpiry < candidate
            ? signedExpiry
            : candidate;
    }

    private GraceFaultDisposition ExpireGraceOnFaultLocked(
        GraceTransition transition,
        ref List<LicenseAlertEvent>? pendingAlerts)
    {
        if (!_snapshot.InGracePeriod)
        {
            return GraceFaultDisposition.GraceExhausted;
        }

        TransitionToGraceExpiredLocked(transition, ref pendingAlerts);
        return GraceFaultDisposition.GraceExhausted;
    }

    private void EnterOrMaintainGraceLocked(
        GraceTransition transition,
        ref List<LicenseAlertEvent>? pendingAlerts)
    {
        if (_snapshot.InGracePeriod)
        {
            if (!string.Equals(_snapshot.GraceReason, transition.Reason, StringComparison.Ordinal))
            {
                _snapshot = _snapshot with
                {
                    SnapshotVersion = NextSnapshotVersion(),
                    GraceReason = transition.Reason,
                };
            }

            return;
        }

        var graceSnapshot = _lastVerifiedSignedSnapshot! with
        {
            SnapshotVersion = NextSnapshotVersion(),
            InGracePeriod = true,
            GraceDeadline = transition.Deadline,
            GraceReason = transition.Reason,
        };

        _snapshot = graceSnapshot;
        UpdateExpiryTimerLocked(graceSnapshot, transition.Now);
        LicenseRuntimeLog.EnteredGracePeriod(
            _logger, graceSnapshot.LicenseId, transition.Reason, transition.Deadline, graceSnapshot.LastVerifiedAt);
        LicenseTelemetry.RecordGraceEntered(graceSnapshot.Edition, transition.Reason);
        QueueAlert(ref pendingAlerts, BuildAlertEvent(LicenseAlertKind.GraceEntered, graceSnapshot, transition.Now));
    }

    private LicenseSnapshot ExpireSignedSnapshotLocked(
        LicenseSnapshot current,
        DateTimeOffset now,
        ref List<LicenseAlertEvent>? pendingAlerts)
    {
        var expired = CreateExpiredSnapshot(current);
        _snapshot = expired;
        CancelOperations();
        if (current.InGracePeriod)
        {
            var reason = current.GraceReason ?? "license-expired";
            var deadline = current.GraceDeadline ?? current.ExpiresAt ?? now;
            LicenseRuntimeLog.GracePeriodExpired(_logger, expired.LicenseId, reason, deadline);
            LicenseTelemetry.RecordGraceExpired(expired.Edition);
            QueueAlert(ref pendingAlerts, BuildAlertEvent(LicenseAlertKind.GraceExpired, current, now));
        }

        LicenseRuntimeLog.LicenseExpired(_logger, expired.LicenseId, expired.ExpiresAt);
        return expired;
    }

    private void TransitionToGraceExpiredLocked(
        GraceTransition transition,
        ref List<LicenseAlertEvent>? pendingAlerts)
    {
        var previous = _snapshot;
        var expired = CreateExpiredSnapshot(previous);
        _snapshot = expired;
        CancelOperations();
        _expiryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        LicenseRuntimeLog.GracePeriodExpired(_logger, expired.LicenseId, transition.Reason, transition.Deadline);
        LicenseTelemetry.RecordGraceExpired(expired.Edition);
        QueueAlert(ref pendingAlerts, BuildAlertEvent(LicenseAlertKind.GraceExpired, previous, transition.Now));
    }

    private void UpdateExpiryTimerLocked(LicenseSnapshot snapshot, DateTimeOffset now)
    {
        var nextDeadline = ResolveNextTimerDeadline(snapshot);
        if (nextDeadline is null)
        {
            _expiryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        var due = nextDeadline.Value - now;
        var clamped = TimeSpan.FromMilliseconds(Math.Clamp(due.TotalMilliseconds, 0, uint.MaxValue - 1));
        _expiryTimer.Change(clamped, Timeout.InfiniteTimeSpan);
    }

    private static DateTimeOffset? ResolveNextTimerDeadline(LicenseSnapshot snapshot)
    {
        if (snapshot.Edition > HonuaEdition.Community && !snapshot.IsValid)
        {
            return null;
        }

        DateTimeOffset? signedDeadline = snapshot.Edition > HonuaEdition.Community ? snapshot.ExpiresAt : null;
        DateTimeOffset? graceDeadline = snapshot.InGracePeriod ? snapshot.GraceDeadline : null;
        if (signedDeadline is null)
        {
            return graceDeadline;
        }

        if (graceDeadline is null)
        {
            return signedDeadline;
        }

        return graceDeadline.Value < signedDeadline.Value ? graceDeadline : signedDeadline;
    }

    private void EvaluateExpiryWarningsLocked(
        LicenseSnapshot snapshot,
        DateTimeOffset now,
        ref List<LicenseAlertEvent>? pendingAlerts)
    {
        if (_suppressExpiryWarnings ||
            snapshot.Edition == HonuaEdition.Community ||
            !snapshot.IsValid ||
            snapshot.ExpiresAt is null)
        {
            return;
        }

        var remainingHours = (snapshot.ExpiresAt.Value - now).TotalHours;
        if (remainingHours <= 0)
        {
            return;
        }

        var check = new ExpiryWarningCheck(snapshot, remainingHours, now);
        foreach (var thresholdHours in CurrentOptions.GetOrderedExpiryWarningLeadHours())
        {
            TryRecordExpiryWarningLocked(check, thresholdHours, ref pendingAlerts);
        }
    }

    private void TryRecordExpiryWarningLocked(
        ExpiryWarningCheck check,
        int thresholdHours,
        ref List<LicenseAlertEvent>? pendingAlerts)
    {
        var snapshot = check.Snapshot;
        if (check.RemainingHours > thresholdHours ||
            !_warningHours.Add((snapshot.LicenseId, snapshot.ExpiresAt, thresholdHours)))
        {
            return;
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
        var alert = BuildAlertEvent(LicenseAlertKind.ExpiryWarning, snapshot, check.Now) with
        {
            ThresholdHours = thresholdHours,
        };
        QueueAlert(ref pendingAlerts, alert);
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

    private static void QueueAlert(ref List<LicenseAlertEvent>? pendingAlerts, LicenseAlertEvent alert)
    {
        pendingAlerts ??= [];
        pendingAlerts.Add(alert);
    }

    private void DispatchPendingAlerts(List<LicenseAlertEvent>? pendingAlerts)
    {
        if (_alertNotifier is null || pendingAlerts is not { Count: > 0 })
        {
            return;
        }

        foreach (var alert in pendingAlerts)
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

    private readonly record struct GraceTransition(string Reason, DateTimeOffset Deadline, DateTimeOffset Now);

    private readonly record struct ExpiryWarningCheck(LicenseSnapshot Snapshot, double RemainingHours, DateTimeOffset Now);

    private enum LicenseLoadTrigger
    {
        Startup = 0,
        Revalidation = 1,
    }

    private enum LicenseValidationFailureKind
    {
        None = 0,
        HardFailure = 1,
        MinorClockSkew = 2,
    }

    private enum GraceFaultDisposition
    {
        NotEligible = 0,
        EnteredOrMaintained = 1,
        GraceExhausted = 2,
    }
}
