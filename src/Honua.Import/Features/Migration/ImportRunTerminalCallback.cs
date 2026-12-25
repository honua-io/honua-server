// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;

namespace Honua.Migration;

// Ends the migration run of a catalog import whose job ended, whether or not a worker was still running it.
internal sealed partial class ImportRunTerminalCallback(
    IServiceScopeFactory scopes, ILogger<ImportRunTerminalCallback> logger) : IJobTerminalCallback
{
    public async ValueTask OnTerminalAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        if (job.Spec.Kind != ExecutionJobKind.GeoServerImport)
        {
            return;
        }

        if (job.Status == ExecutionJobStatus.Cancelled)
        {
            await EndRunAsync(job.OperationId, MigrationRunStatus.Cancelled).ConfigureAwait(false);
        }
        else if (job.Status == ExecutionJobStatus.Failed)
        {
            await EndRunAsync(job.OperationId, MigrationRunStatus.Failed).ConfigureAwait(false);
        }
    }

    internal async Task EndRunAsync(string jobId, MigrationRunStatus status)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IMigrationRunCatalog>() is not { } runs)
        {
            return;
        }

        try
        {
            await runs.EndImportRunAsync(jobId, status).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.MigrationRunNotEnded(logger, jobId, ex);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(79741, LogLevel.Warning, "The outcome of GeoServer import job {JobId} could not be recorded on its migration run")]
        public static partial void MigrationRunNotEnded(ILogger logger, string jobId, Exception exception);
    }
}
