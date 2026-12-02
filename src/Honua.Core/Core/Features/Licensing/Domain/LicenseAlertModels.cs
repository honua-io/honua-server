// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Licensing.Domain;

public enum LicenseAlertKind
{
    ExpiryWarning = 0,

    GraceEntered = 1,

    GraceExpired = 2,

    GraceRecovered = 3,
}

public sealed record LicenseAlertEvent
{
    public required LicenseAlertKind Kind { get; init; }

    public required HonuaEdition Edition { get; init; }

    public string? LicenseId { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public int? DaysUntilExpiry { get; init; }

    public int? ThresholdHours { get; init; }

    public DateTimeOffset? GraceDeadline { get; init; }

    public string? GraceReason { get; init; }

    public DateTimeOffset? LastVerifiedAt { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }
}
