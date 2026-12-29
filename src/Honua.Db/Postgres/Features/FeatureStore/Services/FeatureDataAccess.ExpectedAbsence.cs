// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    private readonly record struct StoredRowVersion(string Table, long ObjectId, string Writer);

    private string AbsenceLockKey(int layerId)
        => string.Create(CultureInfo.InvariantCulture, $"honua:expected-absence|{_tableName}|{layerId}");

    // Read Committed does not report that a row changed while this transaction waited, so the rows are
    // compared with how they stood when it began.
    private async Task RecordUpdatedRowsAsync(
        EditSession session, (int LayerId, FeatureEditBatch Batch) edit, CancellationToken cancellationToken)
    {
        if (edit.Batch.ExpectsAbsence)
        {
            session.UpdatedRows = await ReadUpdatedRowsAsync(session, edit, cancellationToken).ConfigureAwait(false);
        }
    }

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
            throw LayerStillChanging(ex);
        }
    }

    private async Task LockUpdatedRowsAsync(
        EditSession session, (int LayerId, FeatureEditBatch Batch) edit, CancellationToken cancellationToken)
    {
        var objectIds = UpdatedObjectIds(edit.Batch);
        if (objectIds.Length == 0)
        {
            return;
        }

        foreach (var table in UpdatedTables(edit.Batch))
        {
            await using var command = CreateRowCommand(
                session, (edit, objectIds), $"SELECT 1 FROM {table} WHERE {RowsOf(table)} ORDER BY objectid FOR UPDATE");
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var current = await ReadUpdatedRowsAsync(session, edit, cancellationToken).ConfigureAwait(false);
        if (!current.SetEquals(session.UpdatedRows))
        {
            throw new ExpectedAbsenceException("Another request has just changed a feature this request updates.") { LookAgain = true };
        }
    }

    private async Task<HashSet<StoredRowVersion>> ReadUpdatedRowsAsync(
        EditSession session, (int LayerId, FeatureEditBatch Batch) edit, CancellationToken cancellationToken)
    {
        var rows = new HashSet<StoredRowVersion>();
        var objectIds = UpdatedObjectIds(edit.Batch);
        if (objectIds.Length == 0)
        {
            return rows;
        }

        foreach (var table in UpdatedTables(edit.Batch))
        {
            await using var command = CreateRowCommand(
                session, (edit, objectIds), $"SELECT objectid, xmin::text FROM {table} WHERE {RowsOf(table)}");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new StoredRowVersion(table, reader.GetInt64(0), reader.GetString(1)));
            }
        }

        return rows;
    }

    private static bool HasUpdatedRows(FeatureEditBatch batch)
        => !batch.Updates.IsDefaultOrEmpty
           || (!batch.Operations.IsDefaultOrEmpty
               && batch.Operations.Any(static operation => operation.Kind == FeatureEditOperationKind.Update && operation.Feature.HasValue));

    private static long[] UpdatedObjectIds(FeatureEditBatch batch)
    {
        var ids = new HashSet<long>();
        if (!batch.Updates.IsDefaultOrEmpty)
        {
            foreach (var feature in batch.Updates)
            {
                ids.Add(feature.Id);
            }
        }

        if (!batch.Operations.IsDefaultOrEmpty)
        {
            foreach (var operation in batch.Operations)
            {
                if (operation.Kind == FeatureEditOperationKind.Update && operation.Feature.HasValue)
                {
                    ids.Add(operation.Feature.Value.Id);
                }
            }
        }

        return ids.Count == 0 ? [] : [.. ids];
    }

    private string[] UpdatedTables(FeatureEditBatch batch)
        => batch.VersionContext?.VersionId is null ? [_tableName] : [_tableName, VersionEditsTableName];

    private static string RowsOf(string table)
        => table == VersionEditsTableName
            ? "layer_id = $1 AND objectid = ANY($2) AND version_id = $3"
            : "layer_id = $1 AND objectid = ANY($2)";

    private NpgsqlCommand CreateRowCommand(
        EditSession session, ((int LayerId, FeatureEditBatch Batch) Edit, long[] ObjectIds) rows, string sql)
    {
        var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(rows.Edit.LayerId);
        command.Parameters.AddWithValue(rows.ObjectIds);
        if (sql.Contains("$3", StringComparison.Ordinal))
        {
            command.Parameters.AddWithValue(rows.Edit.Batch.VersionContext!.Value.VersionId!.Value);
        }

        return command;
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
                    throw new ExpectedAbsenceException("A feature this request expected to be absent has just been added.") { LookAgain = true };
                }
            }
        }
    }

    private static ExpectedAbsenceException LayerStillChanging(NpgsqlException ex)
        => new("Another request is still changing features on this layer.", ex);

    private static bool IsLockConflict(NpgsqlException ex)
        => ex.InnerException is TimeoutException
            || ex.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled or PostgresErrorCodes.DeadlockDetected;
}
