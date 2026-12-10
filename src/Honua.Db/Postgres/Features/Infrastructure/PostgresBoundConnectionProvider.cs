// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Security;

namespace Honua.Db.Postgres.Features.Infrastructure;

// A source-bound connection and the unwrap of its stored credential.
internal readonly record struct BoundUnwrap(string ConnectionId, UnwrapMark Mark);

internal sealed class PostgresBoundConnectionProvider(
    SecureConnectionDataSourceCache dataSources,
    CachingDatabaseConnectionProvider connections)
{
    public Task<NpgsqlConnectionLease> OpenConnectionAsync(
        string connectionId, string connectionString, CancellationToken cancellationToken = default)
    {
        // Stable IDs allow credential rotation to retire the previous pool. Legacy bindings
        // without an ID are isolated by a digest; never put credentials in a cache identifier.
        var key = string.IsNullOrWhiteSpace(connectionId)
            ? "bound-string:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connectionString)))
            : PoolKey(connectionId);
        return OpenAsync(() => dataSources.Acquire(key, connectionString, preservePrimarySchema: false), cancellationToken);
    }

    // Opens with a credential the key service unwrapped for this read and records that on the pool.
    public Task<NpgsqlConnectionLease> OpenUnwrappedAsync(
        BoundUnwrap unwrap, string connectionString, CancellationToken cancellationToken = default)
        => OpenAsync(
            () => dataSources.AcquireUnwrapped(PoolKey(unwrap.ConnectionId), connectionString, unwrap.Mark),
            cancellationToken);

    // Opens from the existing pool when the same stored ciphertext was unwrapped within
    // Limits:Connections:CredentialUnwrapReuseSeconds. Null means the caller must unwrap.
    public async Task<NpgsqlConnectionLease?> TryOpenUnwrappedAsync(
        BoundUnwrap unwrap, CancellationToken cancellationToken = default)
    {
#pragma warning disable CA2000 // The pin moves into the returned lease; the catch releases it when the open fails.
        var acquisition = dataSources.TryAcquireUnwrapped(PoolKey(unwrap.ConnectionId), unwrap.Mark.Stamp);
#pragma warning restore CA2000
        if (acquisition is null)
        {
            return null;
        }

        try
        {
            return await OpenAsync(() => acquisition, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Admission can fail before the pin is handed over. Releasing twice is harmless.
            acquisition.Dispose();
            throw;
        }
    }

    public UnwrapInstant UnwrapClock() => dataSources.UnwrapClock();

    private static string PoolKey(string connectionId) => "bound-id:" + connectionId;

    private async Task<NpgsqlConnectionLease> OpenAsync(
        Func<SecureConnectionDataSourceCache.Acquisition> acquire, CancellationToken cancellationToken)
    {
        var connection = await connections.OpenConnectionAsync(
            () =>
            {
                var acquisition = acquire();
                return (acquisition.DataSource, acquisition);
            }, cancellationToken).ConfigureAwait(false);
        return new NpgsqlConnectionLease(connection, connection.RequireNpgsqlConnection());
    }
}
