// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.StagedUploads;

internal sealed class StagedUploadOptionsValidator : IValidateOptions<StagedUploadOptions>
{
    public ValidateOptionsResult Validate(string? name, StagedUploadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var valid = options.MaxFileBytes > 0
            && options.MaxOpenSessions > 0
            && options.PartBytes > 0
            && options.SessionLifetime > TimeSpan.Zero
            && options.ArtifactRetention > TimeSpan.Zero
            && options.TombstoneRetention > TimeSpan.Zero
            && options.MaxLeaseDuration > TimeSpan.Zero;
        if (!valid)
        {
            return ValidateOptionsResult.Fail($"Every {StagedUploadOptions.SectionName} setting must be greater than zero.");
        }

        return options.MaxStagedBytes >= options.MaxFileBytes
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{StagedUploadOptions.SectionName}:{nameof(options.MaxStagedBytes)} must be at least {nameof(options.MaxFileBytes)}.");
    }
}
