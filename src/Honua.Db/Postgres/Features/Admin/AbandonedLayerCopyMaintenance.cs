// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed class AbandonedLayerCopyMaintenance(
    PostgreSqlLayerPublishingService publishing, IAdoNetDatabaseConnectionProvider connectionProvider) : IPeriodicMaintenance
{
    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (connectionProvider.GetConnectionString() is { Length: > 0 } connectionString)
        {
            await publishing.ReclaimAbandonedCopiesAsync(connectionString, cancellationToken).ConfigureAwait(false);
        }
    }
}

internal sealed partial class AbandonedLayerCopyMaintenanceService(
    IServiceScopeFactory scopeFactory, ILogger<AbandonedLayerCopyMaintenanceService> logger)
    : PeriodicMaintenanceService<AbandonedLayerCopyMaintenance>(scopeFactory)
{
    protected override TimeSpan Interval => TimeSpan.FromMinutes(10);

    protected override void ReportFailure(Exception exception) => ReclaimFailed(logger, exception);

    [LoggerMessage(
        EventId = 8219,
        Level = LogLevel.Warning,
        Message = "Rows left by interrupted publishes were not removed; the next pass retries")]
    private static partial void ReclaimFailed(ILogger logger, Exception exception);
}
