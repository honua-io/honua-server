// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService : IInterruptedImportCleanup
{
    // A stopped server's target lock ended with its session, so taking the lock proves no live import
    // session owns the target or its staging table.
    public async Task<IInterruptedImportTarget?> TryHoldTargetAsync(ImportProgress interruptedJob, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(interruptedJob);
        var lease = await OpenConnectionAsync(cancellationToken);
        PostgresSessionLockConnections.SessionConnection? session = null;
        try
        {
            session = await _sessionLockConnections.OpenAsync(lease, cancellationToken, hasCallerTransaction: false).ConfigureAwait(false);
            var schema = ResolveTargetSchema(interruptedJob.TargetSchema);
            var table = await ResolvePhysicalTableNameAsync(session.Connection, schema, interruptedJob.TableName, cancellationToken);
#pragma warning disable CA2000 // Ownership moves to the returned HeldInterruptedTarget; disposed in the catch block otherwise.
            var targetLock = await ImportedDatasetSpatialMetadata.TryAcquireSessionLockAsync(session.Connection, (schema, table), cancellationToken);
#pragma warning restore CA2000
            if (targetLock is null)
            {
                await ReleaseAsync((lease, session));
                return null;
            }

            try
            {
                var committed = await ImportedDatasetSpatialMetadata.JobCommittedAsync(
                    session.Connection, (new(_schemaConfiguration.MetadataSchema, schema, table), interruptedJob.JobId), cancellationToken);
                var target = new InterruptedTarget(interruptedJob, (schema, table)) { DataCommitted = committed };
                return new HeldInterruptedTarget(target, (lease, session), targetLock);
            }
            catch
            {
                await targetLock.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await ReleaseAsync((lease, session));
            throw;
        }
    }

    // Each resource is released even when releasing an earlier one fails.
    private static async ValueTask ReleaseAsync(
        (IAsyncDisposable Lease, PostgresSessionLockConnections.SessionConnection? Session) held)
    {
        try
        {
            if (held.Session is not null)
            {
                await held.Session.DisposeAsync();
            }
        }
        finally
        {
            await held.Lease.DisposeAsync();
        }
    }

    private sealed record InterruptedTarget(ImportProgress Job, (string Schema, string Table) Table)
    {
        public bool DataCommitted { get; init; }
    }

    // Validated creates stage under a per-run name and upserts do not stage, so only these modes leave a staging table.
    private sealed class HeldInterruptedTarget(
        InterruptedTarget target,
        (IAsyncDisposable Lease, PostgresSessionLockConnections.SessionConnection Session) connection,
        ImportedDatasetSpatialMetadata.SessionLock targetLock)
        : IInterruptedImportTarget
    {
        public bool DataCommitted => target.DataCommitted;

        public Task DiscardStagingAsync(CancellationToken cancellationToken)
            => target.Job.LoadMode is ImportLoadMode.Replace or ImportLoadMode.CreateOnly or ImportLoadMode.Append
                ? DropStagingTableAsync(connection.Session.Connection, target.Table.Schema, target.Table.Table, cancellationToken)
                : Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await targetLock.DisposeAsync();
            }
            finally
            {
                await ReleaseAsync((connection.Lease, connection.Session));
            }
        }
    }
}
