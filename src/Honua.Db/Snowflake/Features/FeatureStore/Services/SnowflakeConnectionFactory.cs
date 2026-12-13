// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Microsoft.Extensions.Options;
using Snowflake.Data.Client;

namespace Honua.Db.Snowflake.Features.FeatureStore.Services;

internal readonly record struct SnowflakeConnectionTarget(
    DataConnection? Connection,
    string? RequiredConnectionId = null);

internal interface ISnowflakeConnectionFactory
{
    Task<DbConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken);

    Task<DbConnection> OpenAsync(SnowflakeConnectionTarget target, CancellationToken cancellationToken)
        => OpenAsync(target.Connection, cancellationToken);
}

internal sealed class SnowflakeConnectionFactory : ISnowflakeConnectionFactory
{
    private readonly IOptions<SnowflakeOptions> _options;
    private readonly ISecureConnectionResolver? _connectionResolver;

    public SnowflakeConnectionFactory(
        IOptions<SnowflakeOptions> options,
        ISecureConnectionResolver? connectionResolver = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _connectionResolver = connectionResolver;
    }

    public Task<DbConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        => OpenAsync(new SnowflakeConnectionTarget(dataConnection), cancellationToken);

    public async Task<DbConnection> OpenAsync(SnowflakeConnectionTarget target, CancellationToken cancellationToken)
    {
        var connectionString = await ResolveConnectionStringAsync(target, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "No Snowflake connection string is configured. Set 'Snowflake:ConnectionString' or attach a secure DataConnection to the service.");
        }

        var connection = new SnowflakeDbConnection { ConnectionString = connectionString };
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<string?> ResolveConnectionStringAsync(
        SnowflakeConnectionTarget target,
        CancellationToken cancellationToken)
    {
        var dataConnection = target.Connection;
        if (dataConnection is null)
        {
            if (!string.IsNullOrWhiteSpace(target.RequiredConnectionId))
            {
                throw new InvalidOperationException(
                    $"The bound Snowflake connection '{target.RequiredConnectionId}' could not be resolved.");
            }

            return _options.Value.ConnectionString;
        }

        if (!dataConnection.IsActive)
        {
            throw new InvalidOperationException("The bound Snowflake connection is inactive.");
        }

        if (dataConnection.SecretRef is not null && (_connectionResolver is null || dataConnection.ConnectionId == Guid.Empty))
        {
            throw new InvalidOperationException("The bound Snowflake connection is unavailable.");
        }

        if (dataConnection.ConnectionId != Guid.Empty && _connectionResolver is not null)
        {
            var resolved = await _connectionResolver
                .ResolveConnectionStringAsync(dataConnection.ConnectionId, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }

            throw new InvalidOperationException("The bound Snowflake connection could not be resolved.");
        }

        if (!string.IsNullOrWhiteSpace(dataConnection.ConnectionString) && !dataConnection.IsEncrypted)
        {
            return dataConnection.ConnectionString;
        }

        throw new InvalidOperationException("The bound Snowflake connection could not be resolved.");
    }
}
