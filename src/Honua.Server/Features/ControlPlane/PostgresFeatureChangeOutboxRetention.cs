// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.ControlPlane;

// Deletes delivered feature-change outbox rows once they are older than the change history
// window and the change log no longer reads them for their request lineage.
internal sealed class PostgresFeatureChangeOutboxRetention(
    JobStoreDatabase database,
    IOptions<ControlPlaneRetentionOptions> retention,
    TimeProvider? clock = null) : IExpiredRowSweep
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly string _outboxTable = database.Table("feature_change_outbox");
    private readonly string _changesTable = database.Table("feature_changes");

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
                        FROM {_outboxTable} AS entry
                        WHERE entry.status = 'dispatched'
                          AND entry.dispatched_at < @dispatched_before
                          AND NOT EXISTS (
                              SELECT 1 FROM {_changesTable} AS changes WHERE changes.event_id = entry.event_id)
                        LIMIT @batch_size
                        FOR UPDATE SKIP LOCKED)
                    DELETE FROM {_outboxTable} AS target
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
