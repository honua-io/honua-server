// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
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
        GraceFaultOutcome outcome;
        lock (_runtimeLock)
        {
            outcome = EvaluateTransientFaultLocked(reason);
        }

        DispatchAlertIfPresent(outcome.Alert);
        return outcome.Disposition;
    }

    private GraceFaultOutcome EvaluateTransientFaultLocked(string reason)
    {
        if (_disposed || _lastVerifiedSignedSnapshot is null || !_snapshot.IsValid)
        {
            return new GraceFaultOutcome(GraceFaultDisposition.NotEligible, null);
        }

        var options = CurrentOptions;
        var graceWindow = options.GetEffectiveGraceWindow();
        var now = _timeProvider.GetUtcNow();
        if (graceWindow <= TimeSpan.Zero ||
            options.IsLicenseRevoked(_lastVerifiedSignedSnapshot.LicenseId) ||
            IsSignedLicenseExpired(_lastVerifiedSignedSnapshot, now))
        {
            return new GraceFaultOutcome(GraceFaultDisposition.NotEligible, null);
        }

        var transition = new GraceTransition(reason, ResolveGraceDeadlineLocked(graceWindow, now), now);
        return now >= transition.Deadline
            ? ExpireGraceOnFaultLocked(transition)
            : EnterOrMaintainGraceLocked(transition);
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

    private GraceFaultOutcome ExpireGraceOnFaultLocked(GraceTransition transition)
    {
        if (!_snapshot.IsValid && !_snapshot.InGracePeriod)
        {
            return new GraceFaultOutcome(GraceFaultDisposition.GraceExhausted, null);
        }

        var (_, alert) = TransitionToGraceExpiredLocked(transition);
        return new GraceFaultOutcome(GraceFaultDisposition.GraceExhausted, alert);
    }

    private GraceFaultOutcome EnterOrMaintainGraceLocked(GraceTransition transition)
    {
        if (_snapshot.InGracePeriod)
        {
            UpdateGraceReasonIfChangedLocked(transition.Reason);
            return new GraceFaultOutcome(GraceFaultDisposition.EnteredOrMaintained, null);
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
        return new GraceFaultOutcome(
            GraceFaultDisposition.EnteredOrMaintained,
            BuildAlertEvent(LicenseAlertKind.GraceEntered, graceSnapshot, transition.Now));
    }

    private void UpdateGraceReasonIfChangedLocked(string reason)
    {
        if (!string.Equals(_snapshot.GraceReason, reason, StringComparison.Ordinal))
        {
            _snapshot = _snapshot with { SnapshotVersion = NextSnapshotVersion(), GraceReason = reason };
        }
    }

    private SnapshotTransitionResult ExpireSignedSnapshotLocked(LicenseSnapshot current, DateTimeOffset now)
    {
        var expired = CreateExpiredSnapshot(current);
        _snapshot = expired;
        _lastVerifiedSignedSnapshot = null;
        CancelOperations();

        LicenseAlertEvent? alert = null;
        if (current.InGracePeriod)
        {
            var reason = current.GraceReason ?? "license-expired";
            var deadline = current.GraceDeadline ?? current.ExpiresAt ?? now;
            LicenseRuntimeLog.GracePeriodExpired(_logger, expired.LicenseId, reason, deadline);
            LicenseTelemetry.RecordGraceExpired(expired.Edition);
            alert = BuildAlertEvent(LicenseAlertKind.GraceExpired, current, now);
        }

        LicenseRuntimeLog.LicenseExpired(_logger, expired.LicenseId, expired.ExpiresAt);
        return new SnapshotTransitionResult(expired, alert);
    }

    private SnapshotTransitionResult TransitionToGraceExpiredLocked(GraceTransition transition)
    {
        var previous = _snapshot;
        var expired = CreateExpiredSnapshot(previous);
        _snapshot = expired;
        _lastVerifiedSignedSnapshot = null;
        CancelOperations();
        _expiryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        LicenseRuntimeLog.GracePeriodExpired(_logger, expired.LicenseId, transition.Reason, transition.Deadline);
        LicenseTelemetry.RecordGraceExpired(expired.Edition);
        var alert = BuildAlertEvent(LicenseAlertKind.GraceExpired, previous, transition.Now) with
        {
            GraceDeadline = transition.Deadline,
            GraceReason = transition.Reason,
        };
        return new SnapshotTransitionResult(expired, alert);
    }

    private LicenseSnapshot EnforceConfiguredEditionLocked(LicenseSnapshot snapshot)
    {
        var expected = CurrentOptions.Edition ?? (_snapshot.Edition > HonuaEdition.Community
            ? _snapshot.Edition : snapshot.Edition);
        if (expected <= HonuaEdition.Community ||
            (snapshot.ValidationState == LicenseValidationState.Valid && snapshot.Edition >= expected))
        {
            return snapshot;
        }

        return snapshot with
        {
            Edition = expected,
            IsValid = false,
            InGracePeriod = false,
            GraceDeadline = null,
            GraceReason = null,
            ValidationState = snapshot.ValidationState == LicenseValidationState.Valid
                ? LicenseValidationState.Malformed : snapshot.ValidationState,
            ActiveEntitlementKeys = Array.Empty<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            Entitlements = snapshot.Entitlements.Select(item => new Entitlement
            {
                Key = item.Key,
                Name = item.Name,
                IsActive = false,
            }).ToArray(),
        };
    }

    private LicenseAlertEvent? RecordVerifiedOrFailedStateLocked(
        LicenseSnapshot previous,
        LicenseSnapshot current,
        DateTimeOffset now)
    {
        if (current.IsValid && !current.InGracePeriod && current.KeyId is not null)
        {
            _lastVerifiedSignedSnapshot = current;
        }
        else if (!current.IsValid)
        {
            _lastVerifiedSignedSnapshot = null;
        }

        if (!previous.InGracePeriod || !current.IsValid || current.InGracePeriod)
        {
            return null;
        }

        LicenseRuntimeLog.GracePeriodRecovered(_logger, current.LicenseId, current.ExpiresAt);
        LicenseTelemetry.RecordGraceRecovered(current.Edition);
        return BuildAlertEvent(LicenseAlertKind.GraceRecovered, current, now);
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

    private IReadOnlyList<LicenseAlertEvent> EvaluateExpiryWarningsLocked(LicenseSnapshot snapshot, DateTimeOffset now)
    {
        if (_suppressExpiryWarnings ||
            snapshot.Edition == HonuaEdition.Community ||
            !snapshot.IsValid ||
            snapshot.ExpiresAt is null)
        {
            return [];
        }

        var remainingHours = (snapshot.ExpiresAt.Value - now).TotalHours;
        if (remainingHours <= 0)
        {
            return [];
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

        return alerts is null ? [] : alerts;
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

    private void DispatchAlerts(IReadOnlyList<LicenseAlertEvent> alerts)
    {
        if (_alertNotifier is null || alerts.Count == 0)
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

    private readonly record struct GraceTransition(string Reason, DateTimeOffset Deadline, DateTimeOffset Now);

    private readonly record struct GraceFaultOutcome(GraceFaultDisposition Disposition, LicenseAlertEvent? Alert);

    private readonly record struct SnapshotTransitionResult(LicenseSnapshot Snapshot, LicenseAlertEvent? Alert);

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
