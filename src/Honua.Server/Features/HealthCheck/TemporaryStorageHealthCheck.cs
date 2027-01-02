// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Services;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.HealthCheck;

// Features that need no temporary files still work, so this degrades the roll-up and never fails readiness.
internal sealed class TemporaryStorageHealthCheck(IOptions<TemporaryFileOptions> options) : IHealthCheck
{
    public const string CheckName = "temporary-storage";

    // Also creates a missing directory again.
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var faults = TemporaryDirectories.Prepare(Path.GetTempPath(), options.Value.StorageDirectory);
        return Task.FromResult(faults.Count == 0
            ? HealthCheckResult.Healthy("The temporary directories can be used.")
            : new HealthCheckResult(
                context.Registration.FailureStatus,
                $"The directory in {string.Join(" and ", faults.Select(static fault => fault.Setting))} cannot be created or "
                + "written to, is full, or belongs to another user. Uploads and exports that need it fail. Free some space, or set "
                + "a directory that the service user owns and can write to."));
    }
}
