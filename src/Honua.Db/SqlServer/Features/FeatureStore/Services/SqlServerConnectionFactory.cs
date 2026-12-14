// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.SqlServer.Features.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Honua.Db.SqlServer.Features.FeatureStore.Services;

internal readonly record struct SqlServerConnectionTarget(
    DataConnection? Connection,
    string? RequiredConnectionId = null);

internal interface ISqlServerConnectionFactory
{
    Task<SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken);
    Task<SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken);

    Task<SqlConnection> OpenAsync(SqlServerConnectionTarget target, CancellationToken cancellationToken)
        => OpenAsync(target.Connection, cancellationToken);
}

internal sealed class SqlServerConnectionFactory : ISqlServerConnectionFactory
{
    private readonly IOptions<SqlServerOptions> _options;
    private readonly ISecureConnectionResolver? _connectionResolver;

    public SqlServerConnectionFactory(
        IOptions<SqlServerOptions> options,
        ISecureConnectionResolver? connectionResolver = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _connectionResolver = connectionResolver;
    }

    public Task<SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        => OpenAsync(new SqlServerConnectionTarget(dataConnection), cancellationToken);

    public async Task<SqlConnection> OpenAsync(SqlServerConnectionTarget target, CancellationToken cancellationToken)
    {
        var dataConnection = target.Connection;
        if (dataConnection is { IsActive: true } &&
            _options.Value.EnableTransactionalEditing &&
            string.Equals(dataConnection.SecretType, "aws", StringComparison.OrdinalIgnoreCase))
        {
            return await OpenForEditingAsync(dataConnection, cancellationToken).ConfigureAwait(false);
        }

        var connectionString = await ResolveConnectionStringAsync(target, cancellationToken).ConfigureAwait(false);
        return await OpenVerifiedAsync(connectionString, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken)
    {
        var resolver = _connectionResolver ?? throw new InvalidOperationException("A private SQL Server secret is required.");
        var connectionString = await resolver.ResolvePrivateSqlServerSecretAsync(connection, cancellationToken).ConfigureAwait(false);
        return await OpenVerifiedAsync(connectionString, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SqlConnection> OpenVerifiedAsync(string? connectionString, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "No SQL Server connection string is configured. Set 'SqlServer:ConnectionString' or attach a secure DataConnection to the service.");
        }

        // `connectionString` is not guaranteed to have flowed through a builder that mapped
        // Encrypt/TrustServerCertificate: ResolveConnectionStringAsync below can return an
        // operator-supplied secret reference (ISecureConnectionResolver), a raw unencrypted
        // DataConnection.ConnectionString, or static SqlServerOptions.ConnectionString, none of
        // which is guaranteed to carry Encrypt=true. This is the live production query path for
        // every SQL Server feature read, so re-parse and force TLS the same way
        // SqlServerConnectionDriver.TestConnectionAsync does for the admin health-probe path:
        // per the MVP deferrals, secure connections are "encrypted or secret references
        // only" (never unencrypted).
        var encryptedConnectionString = SqlServerConnectionSecurity.RequireEncryption(connectionString);
        var connection = new SqlConnection(encryptedConnectionString);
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
        SqlServerConnectionTarget target,
        CancellationToken cancellationToken)
    {
        var dataConnection = target.Connection;
        if (dataConnection is null)
        {
            if (!string.IsNullOrWhiteSpace(target.RequiredConnectionId))
            {
                throw new InvalidOperationException(
                    $"The bound SQL Server connection '{target.RequiredConnectionId}' could not be resolved.");
            }

            return _options.Value.ConnectionString;
        }

        if (!dataConnection.IsActive ||
            (dataConnection.SecretRef is not null && (_connectionResolver is null || dataConnection.ConnectionId == Guid.Empty)))
        {
            throw new InvalidOperationException("The bound SQL Server connection is unavailable.");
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

            throw new InvalidOperationException("The bound SQL Server connection could not be resolved.");
        }

        if (!string.IsNullOrWhiteSpace(dataConnection.ConnectionString) && !dataConnection.IsEncrypted)
        {
            return dataConnection.ConnectionString;
        }

        throw new InvalidOperationException("The bound SQL Server connection could not be resolved.");
    }
}
