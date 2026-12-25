// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal static class DatabaseConnectionProviderExtensions
{
    public static Task<NpgsqlConnectionLease> OpenNpgsqlConnectionAsync(
        this IAdoNetDatabaseConnectionProvider connectionProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        return LeaseAsync(connectionProvider, connectionProvider.OpenConnectionAsync, cancellationToken);
    }

    public static Task<NpgsqlConnectionLease> OpenLookupNpgsqlConnectionAsync(
        this IAdoNetDatabaseConnectionProvider connectionProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        return LeaseAsync(connectionProvider, connectionProvider.OpenLookupConnectionAsync, cancellationToken);
    }

    public static Task<DbConnection> OpenLookupConnectionAsync(
        this IAdoNetDatabaseConnectionProvider connectionProvider,
        CancellationToken cancellationToken = default)
        => connectionProvider is ILookupConnectionProvider lookups
            ? lookups.OpenLookupConnectionAsync(cancellationToken)
            : connectionProvider.OpenConnectionAsync(cancellationToken);

    private static async Task<NpgsqlConnectionLease> LeaseAsync(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        Func<CancellationToken, Task<DbConnection>> open,
        CancellationToken cancellationToken)
    {
        if (PostgresMutationTransaction.TryBorrow(connectionProvider, out var borrowed))
        {
            return borrowed;
        }

        var dbConnection = await open(cancellationToken).ConfigureAwait(false);
        try
        {
            return new NpgsqlConnectionLease(dbConnection, dbConnection.RequireNpgsqlConnection());
        }
        catch
        {
            await dbConnection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
