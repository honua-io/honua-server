// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane;

// How long a record is kept after its last write once it is terminal. An active record is never deleted.
internal sealed class ControlPlaneRetentionOptions
{
    public const string SectionName = "ControlPlane:Retention";

    internal static readonly TimeSpan ShortestRetention = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan LongestRetention = TimeSpan.FromDays(3650);

    public TimeSpan Proposals { get; set; } = TimeSpan.FromDays(365);

    public TimeSpan OperationInstances { get; set; } = TimeSpan.FromDays(30);

    public TimeSpan WorkflowOperations { get; set; } = TimeSpan.FromDays(7);

    public TimeSpan WorkflowRuns { get; set; } = TimeSpan.FromDays(7);

    // Null opts into unbounded feature-change history (compaction disabled).
    public TimeSpan? FeatureChangeHistory { get; set; } = TimeSpan.FromDays(90);
}

internal sealed class ControlPlaneRetentionOptionsValidator : IValidateOptions<ControlPlaneRetentionOptions>
{
    public ValidateOptionsResult Validate(string? name, ControlPlaneRetentionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        ValidateDuration(nameof(options.Proposals), options.Proposals, failures);
        ValidateDuration(nameof(options.OperationInstances), options.OperationInstances, failures);
        ValidateDuration(nameof(options.WorkflowOperations), options.WorkflowOperations, failures);
        ValidateDuration(nameof(options.WorkflowRuns), options.WorkflowRuns, failures);
        if (options.FeatureChangeHistory is { } featureChangeHistory)
        {
            ValidateDuration(nameof(options.FeatureChangeHistory), featureChangeHistory, failures);
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateDuration(string propertyName, TimeSpan value, List<string> failures)
    {
        if (value < ControlPlaneRetentionOptions.ShortestRetention
            || value > ControlPlaneRetentionOptions.LongestRetention)
        {
            failures.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{propertyName} must be between {ControlPlaneRetentionOptions.ShortestRetention} and {ControlPlaneRetentionOptions.LongestRetention}."));
        }
    }
}
