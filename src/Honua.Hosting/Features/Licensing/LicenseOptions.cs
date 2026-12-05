// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Domain;

namespace Honua.Infrastructure.Licensing;

internal sealed class LicenseOptions
{
    public const string SectionName = "Licensing";
    public const int DefaultGracePeriodHours = 48;
    public const int MaxGracePeriodHours = 72;
    public const int DefaultMinorClockSkewToleranceMinutes = 60;
    public const int MaxMinorClockSkewToleranceMinutes = 180;
    public static readonly int[] DefaultExpiryWarningLeadHours = [30 * 24, 14 * 24, 7 * 24, 24];

    public LicenseMode Mode { get; set; } = LicenseMode.Enabled;

    internal static LicenseMode ParseMode(string? value)
    {
        if (value is null || string.Equals(value.Trim(), nameof(LicenseMode.Enabled), StringComparison.OrdinalIgnoreCase))
        {
            return LicenseMode.Enabled;
        }

        if (string.Equals(value.Trim(), nameof(LicenseMode.Disabled), StringComparison.OrdinalIgnoreCase))
        {
            return LicenseMode.Disabled;
        }

        throw new InvalidOperationException("Licensing:Mode must be Enabled or Disabled. Set an explicit supported mode and restart.");
    }

    public HonuaEdition? Edition { get; set; }

    // Both LicensePath and its .uploaded override must live on persistent storage.
    public string? LicensePath { get; set; }

    // Inline content wins over a file unless an uploaded override exists, and a secret reference keeps the envelope out of the image.
    public string? LicenseContent { get; set; }

    // A secret reference wins over inline content and a file unless an uploaded override exists, and an unresolvable paid license refuses startup.
    public string? LicenseContentSecretRef { get; set; }

    // Separately managed JSON map of key IDs to the same public key format as TrustedKeys.
    public string? TrustedKeysSecretRef { get; set; }

    public Dictionary<string, string> TrustedKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool AllowAdminUpload { get; set; }

    public int ExpiryWarningDays { get; set; } = 30;

    // Configurable proactive warning thresholds in hours before license expiration (default: 30d, 14d, 7d, 24h).
    public int[] ExpiryWarningLeadHours { get; set; } = [.. DefaultExpiryWarningLeadHours];

    // Bounded fail-soft grace window for transient re-validation faults or minor clock skew on an already-verified signed license.
    public int GracePeriodHours { get; set; } = DefaultGracePeriodHours;

    // Upper bound for minor clock skew on a cryptographically verified license during runtime re-validation.
    public int MinorClockSkewToleranceMinutes { get; set; } = DefaultMinorClockSkewToleranceMinutes;

    // License identifiers explicitly revoked by operator configuration; revoked licenses always fail closed immediately.
    public List<string> RevokedLicenseIds { get; set; } = [];

    // Watches LicensePath for zero-downtime file replacement in addition to periodic re-validation.
    public bool EnableHotReloadWatcher { get; set; } = true;

    // This grants every entitlement up to the named edition without a signed license and must not be set in production.
    public string? DevGrantEdition { get; set; }

    internal TimeSpan GetEffectiveGraceWindow()
        => GracePeriodHours <= 0
            ? TimeSpan.Zero
            : TimeSpan.FromHours(Math.Min(GracePeriodHours, MaxGracePeriodHours));

    internal TimeSpan GetMinorClockSkewGraceTolerance()
        => MinorClockSkewToleranceMinutes <= 0
            ? TimeSpan.Zero
            : TimeSpan.FromMinutes(Math.Min(MinorClockSkewToleranceMinutes, MaxMinorClockSkewToleranceMinutes));

    internal IReadOnlyList<int> GetOrderedExpiryWarningLeadHours()
    {
        if (ExpiryWarningLeadHours is not { Length: > 0 })
        {
            return DefaultExpiryWarningLeadHours;
        }

        var normalized = ExpiryWarningLeadHours
            .Where(static hours => hours > 0)
            .Distinct()
            .OrderDescending()
            .ToArray();

        return normalized.Length > 0 ? normalized : DefaultExpiryWarningLeadHours;
    }

    internal bool IsLicenseRevoked(string? licenseId)
    {
        if (string.IsNullOrWhiteSpace(licenseId) || RevokedLicenseIds is not { Count: > 0 })
        {
            return false;
        }

        var normalized = licenseId.Trim();
        return RevokedLicenseIds.Any(id =>
            !string.IsNullOrWhiteSpace(id) &&
            string.Equals(id.Trim(), normalized, StringComparison.OrdinalIgnoreCase));
    }
}
