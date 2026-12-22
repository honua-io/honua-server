// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    // The rows to update are locked before the wait, so a change committed during it cannot be overwritten.
    private async Task ReserveExpectedAbsencesAsync(
        EditSession session, (int LayerId, FeatureEditBatch Batch) edit, CancellationToken cancellationToken)
    {
        if (!edit.Batch.ExpectsAbsence)
        {
            return;
        }

        try
        {
            await LockUpdatedRowsAsync(session, edit, cancellationToken).ConfigureAwait(false);
            await WaitForOtherAbsenceWritersAsync(session, edit.LayerId, cancellationToken).ConfigureAwait(false);
            await EnsureStillAbsentAsync(session, edit.Batch, cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException ex) when (IsLockConflict(ex))
        {
            throw new ExpectedAbsenceException("Another request is still changing features on this layer.", ex);
        }
    }

    private async Task LockUpdatedRowsAsync(
        EditSession session, (int LayerId, FeatureEditBatch Batch) edit, CancellationToken cancellationToken)
    {
        if (edit.Batch.Updates.IsDefaultOrEmpty)
        {
            return;
        }

        var objectIds = edit.Batch.Updates.Select(static feature => feature.Id).ToArray();
        await using var command = new NpgsqlCommand(
            $"SELECT 1 FROM {_tableName} WHERE layer_id = $1 AND objectid = ANY($2) ORDER BY objectid FOR UPDATE",
            session.Connection,
            session.Transaction);
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(edit.LayerId);
        command.Parameters.AddWithValue(objectIds);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (edit.Batch.VersionContext?.VersionId is { } versionId)
        {
            command.CommandText = $"SELECT 1 FROM {VersionEditsTableName} WHERE layer_id = $1 AND objectid = ANY($2) AND version_id = $3 ORDER BY objectid FOR UPDATE";
            command.Parameters.AddWithValue(versionId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // One lock per layer: a batch holds thousands of keys, and a lock for each would exhaust the server's lock table.
    private async Task WaitForOtherAbsenceWritersAsync(EditSession session, int layerId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", session.Connection, session.Transaction);
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(AbsenceLockKey(layerId));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureStillAbsentAsync(EditSession session, FeatureEditBatch batch, CancellationToken cancellationToken)
    {
        foreach (var absence in batch.ExpectedAbsences)
        {
            var search = absence.Statement ?? throw new InvalidOperationException("An expected absence has no prepared search.");
            await using var command = new NpgsqlCommand(search.Query.Sql, session.Connection, session.Transaction);
            ApplyCommandTimeout(command, _queryTimeoutSeconds);
            AddQueryParameters(command, search.FeatureQuery, search.LayerId, search.Query.WhereParameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!absence.RuledOutObjectIds.Contains(reader.GetInt64(0)))
                {
                    throw new ExpectedAbsenceException("A feature this request expected to be absent has just been added.") { RowAppeared = true };
                }
            }
        }
    }

    private static bool IsLockConflict(NpgsqlException ex)
        => ex.InnerException is TimeoutException
            || ex.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled or PostgresErrorCodes.DeadlockDetected;
}
