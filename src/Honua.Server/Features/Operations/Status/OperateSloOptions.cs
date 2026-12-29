// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Operations.Status;

internal sealed class OperateSloOptions
{
    public const string SectionName = "Slo";

    public AvailabilityOptions Availability { get; set; } = new();

    public bool HasAvailabilityTarget
        => Availability.Target is > 0 and < 1;
}

internal sealed class AvailabilityOptions
{
    [Range(0d, 1d)]
    public double? Target { get; set; }

    [Range(1, 30 * 24 * 60 * 60)]
    public int RollingWindowSeconds { get; set; } = 300;
}

internal sealed class OperateSloOptionsValidator : IValidateOptions<OperateSloOptions>
{
    private const int MaxRollingWindowSeconds = 30 * 24 * 60 * 60;

    public ValidateOptionsResult Validate(string? name, OperateSloOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        var availability = options.Availability;
        if (availability.Target is { } target && (!double.IsFinite(target) || target is < 0d or > 1d))
        {
            failures.Add("Availability.Target must be a finite number between 0 and 1.");
        }

        if (availability.RollingWindowSeconds is < 1 or > MaxRollingWindowSeconds)
        {
            failures.Add($"Availability.RollingWindowSeconds must be between 1 and {MaxRollingWindowSeconds}.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
