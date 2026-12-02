// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;

namespace Honua.Alerts.Ops;

internal sealed class OpsLicenseAlertNotifier(IServiceScopeFactory scopeFactory) : ILicenseAlertNotifier
{
    private const string AlertSource = "licensing";

    public async Task NotifyAsync(LicenseAlertEvent alertEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alertEvent);

        await using var scope = scopeFactory.CreateAsyncScope();
        var opsNotifications = scope.ServiceProvider.GetService<OpsNotificationService>();
        if (opsNotifications is null)
        {
            return;
        }

        var notification = BuildNotification(alertEvent);
        await opsNotifications.NotifyAsync(notification, cancellationToken).ConfigureAwait(false);
    }

    internal static OpsNotification BuildNotification(LicenseAlertEvent alertEvent)
    {
        var licenseId = string.IsNullOrWhiteSpace(alertEvent.LicenseId) ? "unknown" : alertEvent.LicenseId;
        var (severity, title, body, dedupeId) = alertEvent.Kind switch
        {
            LicenseAlertKind.ExpiryWarning => FormatExpiryWarning(alertEvent, licenseId),
            LicenseAlertKind.GraceEntered => FormatGraceEntered(alertEvent, licenseId),
            LicenseAlertKind.GraceExpired => FormatGraceExpired(alertEvent, licenseId),
            LicenseAlertKind.GraceRecovered => FormatGraceRecovered(alertEvent, licenseId),
            _ => (AlertSeverity.Warning, "License status alert", "License status requires operator review.", $"other:{licenseId}:{alertEvent.OccurredAt:O}")
        };

        return new OpsNotification
        {
            Source = AlertSource,
            Severity = severity,
            Title = title,
            Body = body,
            DedupeIdentifier = dedupeId,
            Attributes = BuildAttributes(alertEvent, licenseId),
        };
    }

    private static (AlertSeverity Severity, string Title, string Body, string DedupeId) FormatExpiryWarning(
        LicenseAlertEvent alertEvent,
        string licenseId)
    {
        var hours = alertEvent.ThresholdHours ?? 24;
        var windowLabel = hours % 24 == 0
            ? $"{hours / 24} day(s)"
            : $"{hours} hour(s)";
        var expiryText = alertEvent.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture) ?? "unknown";
        var severity = hours <= 24 ? AlertSeverity.Critical : AlertSeverity.Warning;
        return (
            severity,
            $"Honua {alertEvent.Edition} license expires within {windowLabel}",
            $"License '{licenseId}' expires at {expiryText}. Renew the license before expiration to avoid interruption.",
            $"expiry:{licenseId}:{expiryText}:{hours}h");
    }

    private static (AlertSeverity Severity, string Title, string Body, string DedupeId) FormatGraceEntered(
        LicenseAlertEvent alertEvent,
        string licenseId)
    {
        var deadline = alertEvent.GraceDeadline?.ToString("O", CultureInfo.InvariantCulture) ?? "unknown";
        var reason = alertEvent.GraceReason ?? "transient-revalidation-fault";
        return (
            AlertSeverity.Warning,
            $"Honua {alertEvent.Edition} license entered fail-soft grace window",
            $"License '{licenseId}' entered fail-soft grace mode (reason: {reason}). Traffic remains admitted until {deadline}; restore the license source or renew before the grace deadline.",
            $"grace-entered:{licenseId}:{deadline}");
    }

    private static (AlertSeverity Severity, string Title, string Body, string DedupeId) FormatGraceExpired(
        LicenseAlertEvent alertEvent,
        string licenseId)
    {
        var deadline = alertEvent.GraceDeadline?.ToString("O", CultureInfo.InvariantCulture) ?? alertEvent.OccurredAt.ToString("O", CultureInfo.InvariantCulture);
        var reason = alertEvent.GraceReason ?? "transient-revalidation-fault";
        return (
            AlertSeverity.Critical,
            $"Honua {alertEvent.Edition} license fail-soft grace window expired",
            $"License '{licenseId}' exceeded its fail-soft grace deadline ({deadline}; reason: {reason}). Paid operations are now blocked until a valid signed license is restored.",
            $"grace-expired:{licenseId}:{deadline}");
    }

    private static (AlertSeverity Severity, string Title, string Body, string DedupeId) FormatGraceRecovered(
        LicenseAlertEvent alertEvent,
        string licenseId)
    {
        var occurredAt = alertEvent.OccurredAt.ToString("O", CultureInfo.InvariantCulture);
        return (
            AlertSeverity.Info,
            $"Honua {alertEvent.Edition} license recovered from grace window",
            $"License '{licenseId}' was re-verified and exited fail-soft grace mode.",
            $"grace-recovered:{licenseId}:{occurredAt}");
    }

    private static Dictionary<string, string> BuildAttributes(LicenseAlertEvent alertEvent, string licenseId)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["edition"] = alertEvent.Edition.ToString(),
            ["licenseId"] = licenseId,
            ["alertKind"] = alertEvent.Kind.ToString(),
        };

        if (alertEvent.ExpiresAt.HasValue)
        {
            attributes["expiresAt"] = alertEvent.ExpiresAt.Value.ToString("O", CultureInfo.InvariantCulture);
        }

        if (alertEvent.DaysUntilExpiry.HasValue)
        {
            attributes["daysUntilExpiry"] = alertEvent.DaysUntilExpiry.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (alertEvent.ThresholdHours.HasValue)
        {
            attributes["thresholdHours"] = alertEvent.ThresholdHours.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (alertEvent.GraceDeadline.HasValue)
        {
            attributes["graceDeadline"] = alertEvent.GraceDeadline.Value.ToString("O", CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(alertEvent.GraceReason))
        {
            attributes["graceReason"] = alertEvent.GraceReason;
        }

        if (alertEvent.LastVerifiedAt.HasValue)
        {
            attributes["lastVerifiedAt"] = alertEvent.LastVerifiedAt.Value.ToString("O", CultureInfo.InvariantCulture);
        }

        return attributes;
    }
}
