// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;

namespace Honua.Server.Features.HealthCheck;

internal sealed class LicenseDeepProbeCheck(
    ILicenseEntitlementService licensing,
    TimeProvider? timeProvider = null)
{
    public const string InGracePeriodHeader = "X-Honua-License-In-Grace-Period";
    public const string GraceDeadlineHeader = "X-Honua-License-Grace-Deadline";
    public const string DaysUntilExpiryHeader = "X-Honua-License-Days-Until-Expiry";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public ReadinessResult Evaluate(ReadinessResult current)
    {
        var snapshot = licensing.GetSnapshot();
        var headers = BuildDiagnosticHeaders(snapshot, current.Headers);

        if (snapshot.Mode != LicenseMode.Disabled &&
            snapshot.Edition > HonuaEdition.Community &&
            !snapshot.IsValid)
        {
            return ReadinessResult.NotReady("License unavailable", ReadinessReasonCodes.LicenseUnavailable) with
            {
                Headers = headers,
            };
        }

        return headers.Count > 0 ? current with { Headers = headers } : current;
    }

    private Dictionary<string, string> BuildDiagnosticHeaders(
        LicenseSnapshot snapshot,
        IReadOnlyDictionary<string, string>? existing)
    {
        var headers = existing is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(existing, StringComparer.OrdinalIgnoreCase);

        if (snapshot.Mode == LicenseMode.Disabled)
        {
            return headers;
        }

        if (snapshot.InGracePeriod || snapshot.Edition > HonuaEdition.Community || snapshot.ExpiresAt.HasValue)
        {
            headers[InGracePeriodHeader] = snapshot.InGracePeriod ? "true" : "false";
        }

        if (snapshot.InGracePeriod && snapshot.GraceDeadline.HasValue)
        {
            headers[GraceDeadlineHeader] = snapshot.GraceDeadline.Value.ToString("O", CultureInfo.InvariantCulture);
        }

        var daysUntilExpiry = FileBackedLicenseService.ComputeDaysUntilExpiry(
            snapshot.ExpiresAt,
            _timeProvider.GetUtcNow());
        if (daysUntilExpiry.HasValue)
        {
            headers[DaysUntilExpiryHeader] = daysUntilExpiry.Value.ToString(CultureInfo.InvariantCulture);
        }

        return headers;
    }
}
