// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    private async Task<EditSession> OpenEditSessionAsync(
        (int LayerId, FeatureEditBatch Batch) edit, IsolationLevel? isolationLevel, CancellationToken cancellationToken)
    {
        if (!edit.Batch.ExpectedAbsences.IsDefaultOrEmpty)
        {
            return await OpenAbsenceCheckedSessionAsync(edit, isolationLevel, cancellationToken).ConfigureAwait(false);
        }

        if (isolationLevel is not { } level)
        {
            return new EditSession(await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false));
        }

        var (connection, transaction) = await _connectionProvider.OpenTransactionAsync(level, cancellationToken).ConfigureAwait(false);
        return new EditSession(connection) { Transaction = (NpgsqlTransaction)transaction };
    }

    private async Task<EditSession> OpenAbsenceCheckedSessionAsync(
        (int LayerId, FeatureEditBatch Batch) edit, IsolationLevel? isolationLevel, CancellationToken cancellationToken)
    {
        var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var session = new EditSession(connection)
        {
            LockKey = string.Create(CultureInfo.InvariantCulture, $"honua:expected-absence|{_tableName}|{edit.LayerId}"),
        };
        try
        {
            await WaitForOtherAbsenceWritersAsync(session, cancellationToken).ConfigureAwait(false);
            if (isolationLevel is { } level)
            {
                session.Transaction = (NpgsqlTransaction)await connection.BeginTransactionAsync(level, cancellationToken).ConfigureAwait(false);
            }

            await EnsureStillAbsentAsync(session, edit.Batch, cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // One lock per layer: a batch holds thousands of keys, and a lock for each would exhaust the server's lock table.
    // It belongs to the session, not the transaction, so the transaction's snapshot is newer than the previous
    // holder's commit at every isolation level, and a batch that commits row by row holds it throughout.
    private async Task WaitForOtherAbsenceWritersAsync(EditSession session, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended(@lock_key, 0))", session.Connection);
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue("lock_key", session.LockKey!);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException ex) when (IsWaitTimeout(ex))
        {
            throw new ExpectedAbsenceException("Another request is still adding features to this layer.", ex);
        }
    }

    private static bool IsWaitTimeout(NpgsqlException ex)
        => ex.InnerException is TimeoutException
            || ex.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled;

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

    private sealed class EditSession(DbConnection owner) : IAsyncDisposable
    {
        public NpgsqlConnection Connection { get; } = owner.RequireNpgsqlConnection();

        public NpgsqlTransaction? Transaction { get; set; }

        // Released even when the wait for it failed: a cancelled wait can still have been granted the lock.
        public string? LockKey { get; init; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Transaction is not null)
                {
                    await Transaction.DisposeAsync().ConfigureAwait(false);
                }

                await ReleaseLockAsync().ConfigureAwait(false);
            }
            finally
            {
                await owner.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task ReleaseLockAsync()
        {
            if (LockKey is null)
            {
                return;
            }

            try
            {
                await SessionAdvisoryLock.ReleaseAsync(Connection, LockKey).ConfigureAwait(false);
            }
            catch (NpgsqlException)
            {
                // The edit has already committed or rolled back, so its result stands. The lock ends with the
                // session, or when the pool resets the connection for its next use.
            }
        }
    }
}
