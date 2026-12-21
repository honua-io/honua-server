// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.ControlPlane;

// Deletes delivered feature-change outbox rows once they are older than the change history
// window and the change log no longer reads them for their request lineage. Both tables stay in
// the honua schema whatever Database:Schema names.
internal sealed class PostgresFeatureChangeOutboxRetention(
    JobStoreDatabase database,
    IOptions<ControlPlaneRetentionOptions> retention,
    TimeProvider? clock = null) : IExpiredRowSweep
{
    private const string OutboxTable = "honua.feature_change_outbox";
    private const string ChangesTable = "honua.feature_changes";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
    {
        if (batchSize <= 0 || retention.Value.FeatureChangeHistory is not { } historyWindow)
        {
            return Task.FromResult(0);
        }

        var dispatchedBefore = _clock.GetUtcNow() - historyWindow;
        return database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand($"""
                    WITH expired AS (
                        SELECT entry.outbox_id
                        FROM {OutboxTable} AS entry
                        WHERE entry.status = 'dispatched'
                          AND entry.dispatched_at < @dispatched_before
                          AND NOT EXISTS (
                              SELECT 1 FROM {ChangesTable} AS changes WHERE changes.event_id = entry.event_id)
                        LIMIT @batch_size
                        FOR UPDATE SKIP LOCKED)
                    DELETE FROM {OutboxTable} AS target
                    USING expired
                    WHERE target.outbox_id = expired.outbox_id
                    """, connection);
                command.Parameters.Add(new NpgsqlParameter("dispatched_before", NpgsqlDbType.TimestampTz) { Value = dispatchedBefore });
                command.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = batchSize });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.NotAfterSend,
            cancellationToken);
    }
}
