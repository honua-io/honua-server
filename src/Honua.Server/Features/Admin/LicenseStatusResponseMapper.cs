// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Domain;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static class LicenseStatusResponseMapper
{
    internal static LicenseStatusResponse FromInfo(
        LicenseInfo info,
        int expiryWarningDays)
    {
        ArgumentNullException.ThrowIfNull(info);

        var daysUntilExpiry = info.DaysUntilExpiry ?? GetDaysUntilExpiry(info.ExpiresAt);

        return new LicenseStatusResponse
        {
            Mode = info.Mode.ToString().ToLowerInvariant(),
            Edition = info.Edition,
            ExpiresAt = info.ExpiresAt,
            IsValid = info.IsValid,
            ValidationState = info.ValidationState,
            LicensedTo = info.LicensedTo,
            LicenseId = info.LicenseId,
            IssuedAt = info.IssuedAt,
            LastVerifiedAt = info.LastVerifiedAt,
            InGracePeriod = info.InGracePeriod,
            GraceDeadline = info.GraceDeadline,
            GraceReason = info.GraceReason,
            DaysUntilExpiry = daysUntilExpiry,
            ExpiryWarning = IsExpiryWarning(daysUntilExpiry, expiryWarningDays),
            Entitlements = info.Entitlements.Select(ToEntitlementResponse).ToList(),
        };
    }

    internal static LicenseStatusResponse FromStatus(
        LicenseStatus status,
        int expiryWarningDays)
    {
        ArgumentNullException.ThrowIfNull(status);

        var daysUntilExpiry = status.DaysUntilExpiry;

        return new LicenseStatusResponse
        {
            Mode = status.Mode.ToString().ToLowerInvariant(),
            Edition = status.EditionName,
            ExpiresAt = status.ExpiresAt,
            IsValid = status.IsValid,
            ValidationState = status.ValidationState.ToString(),
            LicensedTo = status.LicensedTo,
            LicenseId = status.LicenseId,
            IssuedAt = status.IssuedAt,
            LastVerifiedAt = status.LastVerifiedAt,
            InGracePeriod = status.InGracePeriod,
            GraceDeadline = status.GraceDeadline,
            GraceReason = status.GraceReason,
            DaysUntilExpiry = daysUntilExpiry,
            ExpiryWarning = IsExpiryWarning(daysUntilExpiry, expiryWarningDays),
            Entitlements = (status.Entitlements ?? []).Select(ToEntitlementResponse).ToList(),
        };
    }

    private static EntitlementResponse ToEntitlementResponse(Entitlement entitlement)
        => new()
        {
            Key = entitlement.Key,
            Name = entitlement.Name,
            IsActive = entitlement.IsActive,
        };

    private static int? GetDaysUntilExpiry(DateTimeOffset? expiresAt)
        => expiresAt.HasValue
            ? (int)Math.Ceiling((expiresAt.Value - DateTimeOffset.UtcNow).TotalDays)
            : null;

    private static bool IsExpiryWarning(int? daysUntilExpiry, int expiryWarningDays)
        => daysUntilExpiry.HasValue && daysUntilExpiry.Value <= Math.Max(30, expiryWarningDays);
}
