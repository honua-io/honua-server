// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.StagedUploads;

internal sealed partial class StagedUploadMaintenanceService(
    IServiceScopeFactory scopeFactory,
    IServiceProviderIsService registrations,
    ILogger<StagedUploadMaintenanceService> logger) : PeriodicMaintenanceService<StagedUploadMaintenance>(scopeFactory)
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => registrations.SupportsStagedUploads() ? base.ExecuteAsync(stoppingToken) : Task.CompletedTask;

    protected override void ReportFailure(Exception exception)
    {
        StagedUploadMetrics.ReportOldestOrphanAge(null);
        MaintenanceFailed(logger, exception.GetType().Name);
    }

    [LoggerMessage(EventId = 5651, Level = LogLevel.Warning,
        Message = "Staged upload maintenance failed with {FailureType}; the next sweep retries it.")]
    private static partial void MaintenanceFailed(ILogger logger, string failureType);
}
