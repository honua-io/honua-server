// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.HealthCheck;

internal sealed class LicenseHealthCheck(
    ILicenseEntitlementService licensing,
    IOptions<LicenseOptions> options,
    TimeProvider? timeProvider = null) : IHealthCheck
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var snapshot = licensing.GetSnapshot();
        var now = _timeProvider.GetUtcNow();
        var daysUntilExpiry = FileBackedLicenseService.ComputeDaysUntilExpiry(snapshot.ExpiresAt, now);
        var warningDays = Math.Max(30, options.Value.ExpiryWarningDays);
        var expiryState = daysUntilExpiry.HasValue && daysUntilExpiry.Value <= warningDays
            ? LicenseExpiryState.WarningWindow
            : LicenseExpiryState.Normal;

        var evaluation = new LicenseHealthEvaluation(snapshot, daysUntilExpiry, expiryState);
        var data = BuildData(evaluation);
        return Task.FromResult(EvaluateResult(evaluation, data));
    }

    private static HealthCheckResult EvaluateResult(
        LicenseHealthEvaluation evaluation,
        Dictionary<string, object> data)
    {
        var snapshot = evaluation.Snapshot;
        if (snapshot.Mode == LicenseMode.Disabled)
        {
            return HealthCheckResult.Healthy("Licensing is disabled", data);
        }

        if (snapshot.Edition > HonuaEdition.Community && !snapshot.IsValid)
        {
            return HealthCheckResult.Unhealthy(
                $"Paid license is not valid ({snapshot.ValidationState})",
                data: data);
        }

        if (snapshot.InGracePeriod)
        {
            var deadline = snapshot.GraceDeadline?.ToString("O", CultureInfo.InvariantCulture) ?? "unknown";
            return HealthCheckResult.Degraded(
                $"License operating in fail-soft grace window until {deadline}",
                data: data);
        }

        if (evaluation.ExpiryState == LicenseExpiryState.WarningWindow && evaluation.DaysUntilExpiry.HasValue)
        {
            return HealthCheckResult.Degraded(
                $"License expires in {evaluation.DaysUntilExpiry.Value} day(s)",
                data: data);
        }

        return HealthCheckResult.Healthy("License is valid", data);
    }

    private static Dictionary<string, object> BuildData(LicenseHealthEvaluation evaluation)
    {
        var snapshot = evaluation.Snapshot;
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["mode"] = snapshot.Mode.ToString().ToLowerInvariant(),
            ["edition"] = snapshot.EditionName,
            ["validationState"] = snapshot.ValidationState.ToString(),
            ["isValid"] = snapshot.IsValid,
            ["inGracePeriod"] = snapshot.InGracePeriod,
            ["expiryWarning"] = evaluation.ExpiryState == LicenseExpiryState.WarningWindow,
        };

        if (snapshot.LastVerifiedAt.HasValue)
        {
            data["lastVerifiedAt"] = snapshot.LastVerifiedAt.Value.ToString("O", CultureInfo.InvariantCulture);
        }

        if (snapshot.GraceDeadline.HasValue)
        {
            data["graceDeadline"] = snapshot.GraceDeadline.Value.ToString("O", CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.GraceReason))
        {
            data["graceReason"] = snapshot.GraceReason;
        }

        if (snapshot.ExpiresAt.HasValue)
        {
            data["expiresAt"] = snapshot.ExpiresAt.Value.ToString("O", CultureInfo.InvariantCulture);
        }

        if (evaluation.DaysUntilExpiry.HasValue)
        {
            data["daysUntilExpiry"] = evaluation.DaysUntilExpiry.Value;
        }

        return data;
    }

    private enum LicenseExpiryState
    {
        Normal = 0,
        WarningWindow = 1,
    }

    private readonly record struct LicenseHealthEvaluation(
        LicenseSnapshot Snapshot,
        int? DaysUntilExpiry,
        LicenseExpiryState ExpiryState);
}
