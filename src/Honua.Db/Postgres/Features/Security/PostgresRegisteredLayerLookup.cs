// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Security;

// One lease and one round trip for the layer's metadata and registration. A failed
// batch must leave independent readers free to apply their normal ordering and errors.
internal sealed class PostgresRegisteredLayerLookup
{
    private readonly IAdoNetDatabaseConnectionProvider _provider;
    private readonly string _connectionId;

    private PostgresRegisteredLayerLookup(IAdoNetDatabaseConnectionProvider provider, string connectionId)
    {
        _provider = provider;
        _connectionId = connectionId;
    }

    public static PostgresRegisteredLayerLookup? TryCreate(
        IAdoNetDatabaseConnectionProvider provider, LayerRegistration registration)
        => registration.Registry is PostgresSecureConnectionRegistry postgres
            && postgres.SharesPrimaryProvider(provider)
            && !string.IsNullOrWhiteSpace(registration.ConnectionId)
            && System.Transactions.Transaction.Current is null
            && !PostgresMutationTransaction.TryBorrow(provider, out _)
                ? new PostgresRegisteredLayerLookup(provider, registration.ConnectionId)
                : null;

    public async Task<Result<T>?> TryReadAsync<T>(
        Commands commands,
        Func<NpgsqlDataReader, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        await using var connection = await _provider.OpenLookupNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection.Connection) { EnableErrorBarriers = false };
        if (commands.Policies is { } masks)
        {
            batch.BatchCommands.Add(masks);
        }

        batch.BatchCommands.Add(commands.Metadata);
        batch.BatchCommands.Add(PostgresSecureConnectionRegistry.CreateLookupBatchCommand(_connectionId));
        try
        {
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var value = await read(reader, cancellationToken).ConfigureAwait(false);
            if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The connection result is missing from the registered layer batch.");
            }

            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? TryReadRegistration(reader, value)
                : new Result<T>(value, null);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable
            or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.InsufficientPrivilege)
        {
            return null;
        }
    }

    private static Result<T>? TryReadRegistration<T>(NpgsqlDataReader reader, T value)
    {
        try
        {
            return new Result<T>(value, PostgresSecureConnectionRegistry.ReadDataConnection(reader));
        }
        catch (Exception ex) when (ex is InvalidCastException or ArgumentException or InvalidOperationException or OverflowException)
        {
            // A malformed registration must not supersede an earlier policy denial or a skipped layer.
            return null;
        }
    }

    internal readonly record struct Commands(NpgsqlBatchCommand Metadata, NpgsqlBatchCommand? Policies = null);

    internal readonly record struct Result<T>(T Value, DataConnection? Connection);
}
