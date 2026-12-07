// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    // A caller-owned transaction keeps its own settings; only an owned connection opens the budget transaction.
    private async Task<BudgetedConnection?> OpenBudgetedConnectionAsync(FeatureQuery query, CancellationToken cancellationToken)
    {
        if (query.StatementBudget is not { } budget)
        {
            return null;
        }

        var owner = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (owner.Transaction is not null)
        {
            await owner.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await owner.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await TransactionStatementBudget.ApplyAsync(transaction, budget, cancellationToken).ConfigureAwait(false);
            return new BudgetedConnection(owner, transaction);
        }
        catch
        {
            try
            {
                if (transaction is not null)
                {
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await owner.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    private sealed class BudgetedConnection(NpgsqlConnectionLease owner, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public NpgsqlConnectionLease Lease { get; } = new(owner.Connection, transaction);

        public Task CommitAsync(CancellationToken cancellationToken) => transaction.CommitSafelyAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await owner.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
