// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Attachments;

internal sealed partial class PostgresAttachmentMaintenanceService(
    IServiceScopeFactory scopeFactory, ILogger<PostgresAttachmentMaintenanceService> logger)
    : PeriodicMaintenanceService<PostgresAttachmentMaintenance>(scopeFactory)
{
    protected override void ReportFailure(Exception exception) => MaintenanceFailed(logger, exception);

    [LoggerMessage(EventId = 5590, Level = LogLevel.Warning, Message = "Attachment maintenance failed; durable work will be retried.")]
    private static partial void MaintenanceFailed(ILogger logger, Exception exception);
}
