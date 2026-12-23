// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Hosting;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Attachments;

internal sealed class PostgresAttachmentMaintenance(
    IAdoNetDatabaseConnectionProvider connectionProvider, string schema, PostgresAttachmentStore attachmentStore)
    : IPeriodicMaintenance
{
    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await ExpireStagingAsync(cancellationToken).ConfigureAwait(false);
        await attachmentStore.DrainPendingAttachmentCleanupAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ExpireStagingAsync(CancellationToken cancellationToken)
    {
        var sessions = SchemaSearchPath.QualifyTable("attachment_upload_sessions", schema);
        var receipts = SchemaSearchPath.QualifyTable("attachment_mutation_receipts", schema);
        await using var connectionOwner = await connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = connectionOwner.RequireNpgsqlConnection();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await attachmentStore.ExpireUploadSessionsAsync(
            new AttachmentPublicationTransaction(connection, transaction, cancellationToken), sessions).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            WITH expired AS (
                SELECT ctid FROM {receipts} WHERE expires_at <= clock_timestamp()
                ORDER BY expires_at LIMIT 100 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM {receipts} WHERE ctid IN (SELECT ctid FROM expired);
            """, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }
}
