// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    private async Task<EditSession> OpenEditSessionAsync(
        (int LayerId, FeatureEditBatch Batch) edit, IsolationLevel? isolationLevel, CancellationToken cancellationToken)
    {
        if (isolationLevel is not { } level)
        {
            return new EditSession(await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false));
        }

        var (connection, transaction) = await _connectionProvider.OpenTransactionAsync(level, cancellationToken).ConfigureAwait(false);
        var session = new EditSession(connection) { Transaction = (NpgsqlTransaction)transaction };
        try
        {
            await RecordUpdatedRowsAsync(session, edit, cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class EditSession(DbConnection owner) : IAsyncDisposable
    {
        public NpgsqlConnection Connection { get; } = owner.RequireNpgsqlConnection();

        public NpgsqlTransaction? Transaction { get; init; }

        public IReadOnlySet<StoredRowVersion> UpdatedRows { get; set; } = ImmutableHashSet<StoredRowVersion>.Empty;

        public async ValueTask DisposeAsync()
        {
            await using var connection = owner.ConfigureAwait(false);
            if (Transaction is not null)
            {
                await Transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
