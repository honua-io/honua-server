// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Coordination;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    // Requests on this server queue here for a layer before they hold a connection, so a busy layer
    // cannot use up the pool.
    private static readonly KeyedAsyncLock AbsenceWriters = new();

    private string AbsenceLockKey(int layerId)
        => string.Create(CultureInfo.InvariantCulture, $"honua:expected-absence|{_tableName}|{layerId}");

    private async Task<EditSession> OpenEditSessionAsync(
        (int LayerId, FeatureEditBatch Batch) edit, IsolationLevel? isolationLevel, CancellationToken cancellationToken)
    {
        var turn = edit.Batch.ExpectsAbsence
            ? await AbsenceWriters.AcquireAsync(AbsenceLockKey(edit.LayerId), cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            if (isolationLevel is not { } level)
            {
                return new EditSession(await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false), turn);
            }

            var (connection, transaction) = await _connectionProvider.OpenTransactionAsync(level, cancellationToken).ConfigureAwait(false);
            return new EditSession(connection, turn) { Transaction = (NpgsqlTransaction)transaction };
        }
        catch
        {
            turn?.Dispose();
            throw;
        }
    }

    private sealed class EditSession(DbConnection owner, IDisposable? turn) : IAsyncDisposable
    {
        public NpgsqlConnection Connection { get; } = owner.RequireNpgsqlConnection();

        public NpgsqlTransaction? Transaction { get; init; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Transaction is not null)
                {
                    await Transaction.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await owner.DisposeAsync().ConfigureAwait(false);
                turn?.Dispose();
            }
        }
    }
}
