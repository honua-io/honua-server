// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Import.FileImport.Durable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Alerts.Ops;

// A throwing notification must not block the job's terminal transition, and the callback opens a scope because it is a singleton.
internal sealed partial class OpsJobTerminalCallback : IJobTerminalCallback
{
    private const string OpsSource = "job";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AlertOptions _options;
    private readonly ILogger<OpsJobTerminalCallback> _logger;

    public OpsJobTerminalCallback(
        IServiceScopeFactory scopeFactory,
        IOptions<AlertOptions> options,
        ILogger<OpsJobTerminalCallback> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async ValueTask OnTerminalAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        // A user's failed data import is the only job failure sent straight away; other failed jobs become
        // findings, which remind on the findings cadence and show in the Console.
        if (job.Status != ExecutionJobStatus.Failed || job.Spec.Kind != ExecutionJobKind.FileImport || !_options.Ops.Enabled)
        {
            return;
        }

        var notification = FailedImportNotice(job);

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var opsNotifier = scope.ServiceProvider.GetRequiredService<OpsNotificationService>();
            await opsNotifier.NotifyAsync(notification, cancellationToken).ConfigureAwait(false);
        }
        // Intentional catch-all: best-effort notification. A failed notification
        // must not block the job terminal transition that raised it.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogNotifyFailed(_logger, job.OperationId, ex);
        }
    }

    internal static OpsNotification FailedImportNotice(ExecutionJobRecord job)
    {
        var parameters = job.Spec.Parameters;
        var table = parameters.TryGetValue(FileImportJobParameters.TableName, out var name)
            && !string.IsNullOrWhiteSpace(name) ? name : null;
        var file = parameters.TryGetValue(FileImportJobParameters.FileName, out var fileName)
            && !string.IsNullOrWhiteSpace(fileName) ? $" from {fileName}" : "";
        var dataset = table is null ? "a Dataset" : $"the Dataset '{table}'";
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = "import" };
        if (table is not null)
        {
            attributes["importReport"] = $"{ImportReportRoutes.Reports}?table={Uri.EscapeDataString(table)}";
        }

        return new OpsNotification
        {
            Source = OpsSource,
            Severity = AlertSeverity.Warning,
            Title = table is null ? "A data import failed" : $"The import into {table} failed",
            Body = $"The import{file} into {dataset} did not finish, so the Dataset was not changed.",
            WhatToDo = "Open the Dataset's import report to see why each row or the whole file was rejected, fix the file and import it again.",
            DedupeIdentifier = $"{job.OperationId}:{job.Status}",
            JobId = job.OperationId,
            OperationInstanceId = job.Audit.OperationInstanceId,
            CorrelationId = job.Audit.CorrelationId,
            AuditId = job.Audit.AuditId,
            Attributes = attributes,
        };
    }

    [LoggerMessage(EventId = 9453, Level = LogLevel.Warning, Message = "Ops notification for failed job {OperationId} could not be enqueued.")]
    private static partial void LogNotifyFailed(ILogger logger, string operationId, Exception exception);
}
