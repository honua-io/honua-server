// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Redshift.Features.FeatureStore.Services;

internal readonly record struct RedshiftConnectionTarget(
    DataConnection? Connection,
    string? RequiredConnectionId = null);

internal interface IRedshiftConnectionFactory
{
    Task<NpgsqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken);

    Task<NpgsqlConnection> OpenAsync(RedshiftConnectionTarget target, CancellationToken cancellationToken)
        => OpenAsync(target.Connection, cancellationToken);
}

internal sealed class RedshiftConnectionFactory : IRedshiftConnectionFactory
{
    private readonly IOptions<RedshiftOptions> _options;
    private readonly ISecureConnectionResolver? _connectionResolver;

    public RedshiftConnectionFactory(
        IOptions<RedshiftOptions> options,
        ISecureConnectionResolver? connectionResolver = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _connectionResolver = connectionResolver;
    }

    public Task<NpgsqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        => OpenAsync(new RedshiftConnectionTarget(dataConnection), cancellationToken);

    public async Task<NpgsqlConnection> OpenAsync(RedshiftConnectionTarget target, CancellationToken cancellationToken)
    {
        var connectionString = await ResolveConnectionStringAsync(target, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "No Redshift connection string is configured. Set 'Redshift:ConnectionString' or attach a secure DataConnection to the service.");
        }

        var connection = new NpgsqlConnection(connectionString);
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
        RedshiftConnectionTarget target,
        CancellationToken cancellationToken)
    {
        var dataConnection = target.Connection;
        if (dataConnection is null)
        {
            if (!string.IsNullOrWhiteSpace(target.RequiredConnectionId))
            {
                throw new InvalidOperationException(
                    $"The bound Redshift connection '{target.RequiredConnectionId}' could not be resolved.");
            }

            return _options.Value.ConnectionString;
        }

        if (!dataConnection.IsActive)
        {
            throw new InvalidOperationException("The bound Redshift connection is inactive.");
        }

        if (!string.IsNullOrWhiteSpace(dataConnection.SecretRef)
            && (_connectionResolver is null || dataConnection.ConnectionId == Guid.Empty))
        {
            throw new InvalidOperationException("The bound Redshift connection is unavailable.");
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

            throw new InvalidOperationException("The bound Redshift connection could not be resolved.");
        }

        if (!string.IsNullOrWhiteSpace(dataConnection.ConnectionString)
            && !dataConnection.IsEncrypted
            && dataConnection.EncryptedConnectionString.Length == 0)
        {
            return dataConnection.ConnectionString;
        }

        throw new InvalidOperationException("The bound Redshift connection could not be resolved.");
    }
}
