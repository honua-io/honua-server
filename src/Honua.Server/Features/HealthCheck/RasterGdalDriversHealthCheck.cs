// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Honua.Server.Features.HealthCheck;

// Names the PostGIS GDAL drivers the database has disabled, so an operator sees why raster import
// and rendering fail instead of customers being told their files are bad. Feature serving still
// works, so this degrades the roll-up and never fails readiness.
internal sealed class RasterGdalDriversHealthCheck(IRasterStorageAvailability? rasterStorage = null) : IHealthCheck
{
    public const string CheckName = "raster-gdal-drivers";
    public const string DisabledDriversDataKey = "disabledDrivers";

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (rasterStorage is null
            || !await rasterStorage.IsInstalledAsync(cancellationToken).ConfigureAwait(false))
        {
            return HealthCheckResult.Healthy("Raster storage is not installed, so no GDAL drivers are needed.");
        }

        var disabledDrivers = await rasterStorage.FindDisabledGdalDriversAsync(cancellationToken).ConfigureAwait(false);
        if (disabledDrivers.Count == 0)
        {
            return HealthCheckResult.Healthy("The GDAL drivers raster import and rendering need are enabled.");
        }

        return new HealthCheckResult(
            context.Registration.FailureStatus,
            RasterStorageUnavailableException.DisabledGdalDriversMessage(disabledDrivers),
            data: new Dictionary<string, object> { [DisabledDriversDataKey] = disabledDrivers.ToArray() });
    }
}
