// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Hosting;
using Honua.Core.Features.StagedUploads.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.StagedUploads;

internal sealed partial class StagedUploadOrphanSweepService(
    IServiceScopeFactory scopeFactory,
    IServiceProviderIsService registrations,
    ILogger<StagedUploadOrphanSweepService> logger) : PeriodicMaintenanceService<StagedUploadOrphanSweep>(scopeFactory)
{
    private static readonly TimeSpan _sweepInterval = TimeSpan.FromHours(1);

    protected override TimeSpan Interval => _sweepInterval;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => registrations.SupportsStagedUploads() && registrations.IsService(typeof(IStagedContentInventory))
            ? base.ExecuteAsync(stoppingToken)
            : Task.CompletedTask;

    protected override void ReportFailure(Exception exception) => OrphanSweepFailed(logger, exception.GetType().Name);

    [LoggerMessage(EventId = 5653, Level = LogLevel.Warning,
        Message = "Staged upload orphan sweep failed with {FailureType}; the next sweep retries it.")]
    private static partial void OrphanSweepFailed(ILogger logger, string failureType);
}
