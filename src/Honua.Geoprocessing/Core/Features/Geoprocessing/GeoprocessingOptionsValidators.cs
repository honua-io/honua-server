// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Geoprocessing.CustomCode;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

[OptionsValidator]
internal sealed partial class ExecutionAdmissionOptionsValidator : IValidateOptions<ExecutionAdmissionOptions>;

[OptionsValidator]
internal sealed partial class GeoprocessingExecutorOptionsValidator : IValidateOptions<GeoprocessingExecutorOptions>;

internal static class GeoprocessingDurationLimits
{
    public const string ResultRetentionMessage = "GeoprocessingExecutorOptions.ResultRetention must be between 1 minute and 30 days";
    public const string JobTimeoutMessage = "CustomCodeOptions.JobTimeout must be between 1 minute and 24 hours";
    public const string TokenGraceMessage = "CustomCodeOptions.TokenGrace must be between 30 seconds and 1 hour";

    public static bool HasValidResultRetention(GeoprocessingExecutorOptions options)
        => IsWithin(options.ResultRetention, TimeSpan.FromMinutes(1), TimeSpan.FromDays(30));

    public static bool HasValidJobTimeout(CustomCodeOptions options)
        => IsWithin(options.JobTimeout, TimeSpan.FromMinutes(1), TimeSpan.FromHours(24));

    public static bool HasValidTokenGrace(CustomCodeOptions options)
        => IsWithin(options.TokenGrace, TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));

    private static bool IsWithin(TimeSpan value, TimeSpan minimum, TimeSpan maximum)
        => value >= minimum && value <= maximum;
}
