// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Licensing.Domain;

namespace Honua.Infrastructure.Licensing;

internal sealed partial class FileBackedLicenseService
{
    private LicenseSnapshot? _lastVerifiedSignedSnapshot;
    private DateTimeOffset? _lastVerifiedUtc;
    private long? _lastVerifiedTimestamp;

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

        CancelOperations(outcome.CancellationToCancel);
        DispatchAlertIfPresent(outcome.Alert);
        return outcome.Disposition;
    }

    private GraceFaultOutcome EvaluateTransientFaultLocked(string reason)
    {
        if (_disposed)
        {
            return new GraceFaultOutcome(GraceFaultDisposition.NotEligible, null);
        }

        if (!_snapshot.IsValid)
        {
            return new GraceFaultOutcome(GraceFaultDisposition.GraceExhausted, null);
        }

        if (_lastVerifiedSignedSnapshot is null)
        {
            return new GraceFaultOutcome(GraceFaultDisposition.NotEligible, null);
        }

        var options = CurrentOptions;
        var graceWindow = options.GetEffectiveGraceWindow();
        var (effectiveNow, _) = EvaluateMonotonicNowLocked(_timeProvider.GetUtcNow());
        if (graceWindow <= TimeSpan.Zero ||
            options.IsLicenseRevoked(_lastVerifiedSignedSnapshot.LicenseId) ||
            IsSignedLicenseExpired(_lastVerifiedSignedSnapshot, effectiveNow))
        {
            return new GraceFaultOutcome(GraceFaultDisposition.NotEligible, null);
        }

        var transition = new GraceTransition(reason, ResolveGraceDeadlineLocked(graceWindow, effectiveNow), effectiveNow);
        return effectiveNow >= transition.Deadline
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

        var (_, alert, cancellationToCancel) = TransitionToGraceExpiredLocked(transition);
        return new GraceFaultOutcome(GraceFaultDisposition.GraceExhausted, alert, cancellationToCancel);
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
        var cancellationToCancel = ScheduleOperationCancellationLocked();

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
        return new SnapshotTransitionResult(expired, alert, cancellationToCancel);
    }

    private SnapshotTransitionResult TransitionToGraceExpiredLocked(GraceTransition transition)
    {
        var previous = _snapshot;
        var expired = CreateExpiredSnapshot(previous);
        _snapshot = expired;
        _lastVerifiedSignedSnapshot = null;
        var cancellationToCancel = ScheduleOperationCancellationLocked();
        _expiryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        LicenseRuntimeLog.GracePeriodExpired(_logger, expired.LicenseId, transition.Reason, transition.Deadline);
        LicenseTelemetry.RecordGraceExpired(expired.Edition);
        var alert = BuildAlertEvent(LicenseAlertKind.GraceExpired, previous, transition.Now) with
        {
            GraceDeadline = transition.Deadline,
            GraceReason = transition.Reason,
        };
        return new SnapshotTransitionResult(expired, alert, cancellationToCancel);
    }

    private LicenseSnapshot EnforceConfiguredEditionLocked(LicenseSnapshot snapshot)
    {
        var expected = CurrentOptions.Edition
            ?? (snapshot.ValidationState == LicenseValidationState.Valid
                ? snapshot.Edition
                : _snapshot.Edition > HonuaEdition.Community
                    ? _snapshot.Edition
                    : snapshot.Edition);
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

    private static readonly TimeSpan ClockJitterTolerance = TimeSpan.FromSeconds(5);

    private (DateTimeOffset EffectiveNow, TimeSpan BackwardSkew) EvaluateMonotonicNowLocked(DateTimeOffset wallNow)
    {
        if (_lastVerifiedUtc is not { } anchorUtc || _lastVerifiedTimestamp is not { } anchorTimestamp)
        {
            return (wallNow, TimeSpan.Zero);
        }

        var elapsed = _timeProvider.GetElapsedTime(anchorTimestamp);
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        var minimumNow = anchorUtc + elapsed;
        if (wallNow >= minimumNow)
        {
            return (wallNow, TimeSpan.Zero);
        }

        var backwardSkew = minimumNow - wallNow;
        return wallNow >= anchorUtc && backwardSkew <= ClockJitterTolerance
            ? (wallNow, TimeSpan.Zero)
            : (minimumNow, backwardSkew);
    }

    private static TimeSpan ResolveClockRollbackHardLimit(LicenseOptions options)
    {
        var minorTolerance = options.GetMinorClockSkewGraceTolerance();
        return minorTolerance > IssuedAtClockSkew ? minorTolerance : IssuedAtClockSkew;
    }

    private SnapshotTransitionResult ApplyClockRollbackFaultLocked(LicenseSnapshot current)
    {
        var malformed = CreateSnapshot(
            current.Edition,
            isValid: false,
            LicenseValidationState.Malformed,
            NextSnapshotVersion(),
            new SignedLicensePayload
            {
                LicenseId = current.LicenseId,
                LicensedTo = current.LicensedTo,
                IssuedAt = current.IssuedAt,
                ExpiresAt = current.ExpiresAt,
            },
            current.KeyId) with
        {
            LastVerifiedAt = current.LastVerifiedAt,
        };
        _snapshot = malformed;
        _lastVerifiedSignedSnapshot = null;
        var cancellationToCancel = ScheduleOperationCancellationLocked();
        _expiryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        LicenseRuntimeLog.LicenseMalformed(_logger, "clock-rollback");
        return new SnapshotTransitionResult(malformed, null, cancellationToCancel);
    }

    private LicenseAlertEvent? RecordVerifiedOrFailedStateLocked(
        LicenseSnapshot previous,
        LicenseSnapshot current,
        DateTimeOffset now)
    {
        if (current.IsValid && !current.InGracePeriod && current.KeyId is not null)
        {
            _lastVerifiedSignedSnapshot = current;
            var (effectiveNow, _) = EvaluateMonotonicNowLocked(now);
            _lastVerifiedUtc = effectiveNow;
            _lastVerifiedTimestamp = _timeProvider.GetTimestamp();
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

    private readonly record struct GraceTransition(string Reason, DateTimeOffset Deadline, DateTimeOffset Now);

    private readonly record struct GraceFaultOutcome(
        GraceFaultDisposition Disposition,
        LicenseAlertEvent? Alert,
        CancellationTokenSource? CancellationToCancel = null);

    private readonly record struct SnapshotTransitionResult(
        LicenseSnapshot Snapshot,
        LicenseAlertEvent? Alert,
        CancellationTokenSource? CancellationToCancel = null);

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
