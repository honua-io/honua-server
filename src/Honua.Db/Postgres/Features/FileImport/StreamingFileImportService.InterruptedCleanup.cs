// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService : IInterruptedImportCleanup
{
    // A stopped server's target lock ended with its session, so taking the lock proves no live import
    // owns the staging table. Validated creates stage under a per-run name and upserts do not stage.
    public async Task DiscardStagingAsync(ImportProgress interruptedJob, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interruptedJob);
        if (interruptedJob.LoadMode is not (ImportLoadMode.Replace or ImportLoadMode.CreateOnly or ImportLoadMode.Append))
        {
            return;
        }

        await using var lease = await OpenConnectionAsync(cancellationToken);
        await using var session = await _sessionLockConnections
            .OpenAsync(lease, cancellationToken, hasCallerTransaction: false)
            .ConfigureAwait(false);
        var schema = ResolveTargetSchema(interruptedJob.TargetSchema);
        var table = await ResolvePhysicalTableNameAsync(session.Connection, schema, interruptedJob.TableName, cancellationToken);
        await using var targetLock = await ImportedDatasetSpatialMetadata.TryAcquireSessionLockAsync(
            session.Connection, (schema, table), cancellationToken);
        if (targetLock is not null)
        {
            await DropStagingTableAsync(session.Connection, schema, table, cancellationToken);
        }
    }
}
