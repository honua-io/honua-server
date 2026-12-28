// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.Postgres.Features.Security;

internal sealed class PostgresSecureConnectionRegistry : ISecureConnectionRegistry, IGuardedSecureConnectionRegistry
{
    private readonly IPrimaryDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostgresSecureConnectionRegistry> _logger;
    private readonly SecureConnectionDataSourceCache _dataSources;

    internal string MetadataSchema { get; init; } = PostgresSchemaConfiguration.DefaultMetadataSchema;

    private string MetadataCurrentTable => SchemaSearchPath.QualifyTable("metadata_v2_current", MetadataSchema);

    private string StorageBindingsIdxTable => SchemaSearchPath.QualifyTable("metadata_v2_storage_bindings_idx", MetadataSchema);

    private static void EnsureValidConnection(DataConnection connection)
    {
        if (!connection.Validate())
        {
            throw new InvalidOperationException("Data connection configuration is invalid.");
        }
    }

    private static string ToLowerString(ConnectionHealthStatus status) => status switch
    {
        ConnectionHealthStatus.Unknown => "unknown",
        ConnectionHealthStatus.Healthy => "healthy",
        ConnectionHealthStatus.Unhealthy => "unhealthy",
        // The schema check constraint permits only healthy, unhealthy, or unknown.
        ConnectionHealthStatus.Warning => "unhealthy",
        _ => "unknown"
    };

    private static string ToLowerString(CoreSslMode mode) => mode switch
    {
        CoreSslMode.Disable => "disable",
        CoreSslMode.Allow => "allow",
        CoreSslMode.Prefer => "prefer",
        CoreSslMode.Require => "require",
        CoreSslMode.VerifyCa => "verify-ca",
        CoreSslMode.VerifyFull => "verify-full",
        _ => mode.ToString().ToLowerInvariant()
    };

    // Logger message delegates for performance
    private static readonly Action<ILogger, string, Guid, Exception?> _logConnectionCreated =
        LoggerMessage.Define<string, Guid>(LogLevel.Information, new EventId(1, nameof(_logConnectionCreated)),
            "Created secure connection configuration '{Name}' with ID {ConnectionId}");

    private static readonly Action<ILogger, string, Exception?> _logConnectionNameExists =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(2, nameof(_logConnectionNameExists)),
            "Failed to create connection '{Name}' - name already exists");

    private static readonly Action<ILogger, string, Exception?> _logConnectionCreationFailure =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(3, nameof(_logConnectionCreationFailure)),
            "Failed to create secure connection configuration '{Name}'");

    private static readonly Action<ILogger, Guid, Exception?> _logConnectionRetrievalFailure =
        LoggerMessage.Define<Guid>(LogLevel.Error, new EventId(4, nameof(_logConnectionRetrievalFailure)),
            "Failed to retrieve connection configuration with ID {ConnectionId}");

    private static readonly Action<ILogger, string, Exception?> _logConnectionNameRetrievalFailure =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(5, nameof(_logConnectionNameRetrievalFailure)),
            "Failed to retrieve connection configuration '{Name}'");

    private static readonly Action<ILogger, int, Exception?> _logConnectionsRetrieved =
        LoggerMessage.Define<int>(LogLevel.Debug, new EventId(6, nameof(_logConnectionsRetrieved)),
            "Retrieved {Count} active connection configurations");

    private static readonly Action<ILogger, Exception?> _logConnectionsRetrievalFailure =
        LoggerMessage.Define(LogLevel.Error, new EventId(7, nameof(_logConnectionsRetrievalFailure)),
            "Failed to retrieve active connection configurations");

    private static readonly Action<ILogger, string, Guid, Exception?> _logConnectionUpdated =
        LoggerMessage.Define<string, Guid>(LogLevel.Information, new EventId(8, nameof(_logConnectionUpdated)),
            "Updated secure connection configuration '{Name}' with ID {ConnectionId}");

    private static readonly Action<ILogger, string, Exception?> _logConnectionUpdateFailure =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(9, nameof(_logConnectionUpdateFailure)),
            "Failed to update secure connection configuration '{Name}'");

    private static readonly Action<ILogger, Guid, Exception?> _logConnectionDeleted =
        LoggerMessage.Define<Guid>(LogLevel.Information, new EventId(10, nameof(_logConnectionDeleted)),
            "Deleted secure connection configuration with ID {ConnectionId}");

    private static readonly Action<ILogger, Guid, Exception?> _logConnectionNotFoundForDeletion =
        LoggerMessage.Define<Guid>(LogLevel.Warning, new EventId(11, nameof(_logConnectionNotFoundForDeletion)),
            "No connection configuration found with ID {ConnectionId} for deletion");

    private static readonly Action<ILogger, Guid, Exception?> _logConnectionDeletionFailure =
        LoggerMessage.Define<Guid>(LogLevel.Error, new EventId(12, nameof(_logConnectionDeletionFailure)),
            "Failed to delete connection configuration with ID {ConnectionId}");

    private static readonly Action<ILogger, Guid, Exception?> _logConnectionNotFoundForTest =
        LoggerMessage.Define<Guid>(LogLevel.Warning, new EventId(13, nameof(_logConnectionNotFoundForTest)),
            "Cannot test connection - configuration with ID {ConnectionId} not found");

    private static readonly Action<ILogger, Guid, string, Exception?> _logHealthStatusUpdated =
        LoggerMessage.Define<Guid, string>(LogLevel.Debug, new EventId(15, nameof(_logHealthStatusUpdated)),
            "Updated health status for connection {ConnectionId} to {HealthStatus}");

    private static readonly Action<ILogger, Guid, Exception?> _logHealthStatusUpdateFailure =
        LoggerMessage.Define<Guid>(LogLevel.Error, new EventId(16, nameof(_logHealthStatusUpdateFailure)),
            "Failed to update health status for connection {ConnectionId}");

    public PostgresSecureConnectionRegistry(
        IPrimaryDatabaseConnectionProvider connectionProvider,
        ILogger<PostgresSecureConnectionRegistry> logger,
        SecureConnectionDataSourceCache dataSources)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataSources = dataSources ?? throw new ArgumentNullException(nameof(dataSources));
    }

    public async Task<DataConnection> CreateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        EnsureValidConnection(connection);

        const string sql = """
            INSERT INTO honua.data_connections (
                connection_id, name, description, host, port, database_name, username,
                provider_name,
                ssl_required, ssl_mode, connection_string_encrypted, encryption_key_version,
                secret_ref, secret_type, created_by, is_active
            ) VALUES (
                @connection_id, @name, @description, @host, @port, @database_name, @username,
                @provider_name,
                @ssl_required, @ssl_mode, @connection_string_encrypted, @encryption_key_version,
                @secret_ref, @secret_type, @created_by, @is_active
            )
            """;

        try
        {
            await using var dbConnection = await _connectionProvider.OpenConnectionAsync(cancellationToken);
            await using var command = dbConnection.CreateCommand();

            command.CommandText = sql;
            AddConnectionParameters(command, connection);

            await command.ExecuteNonQueryAsync(cancellationToken);

            connection.Id = connection.ConnectionId.ToString("D");
            _logConnectionCreated(_logger, connection.Name, connection.ConnectionId, null);

            return connection;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            _logConnectionNameExists(_logger, connection.Name, null);
            throw new InvalidOperationException($"Connection name '{connection.Name}' already exists", ex);
        }
        catch (Exception ex)
        {
            _logConnectionCreationFailure(_logger, connection.Name, ex);
            throw;
        }
    }

    internal bool SharesPrimaryProvider(IAdoNetDatabaseConnectionProvider provider)
        => ReferenceEquals(_connectionProvider, provider)
           || provider is SecureConnectionAwareDatabaseProvider secure && secure.UsesDefaultProvider(_connectionProvider);

    private static (string Sql, NpgsqlParameter Parameter) LookupById(Guid id)
        => (ConnectionListSql + "\nWHERE connection_id = @connection_id", new NpgsqlParameter("@connection_id", id));

    private static (string Sql, NpgsqlParameter Parameter) LookupByName(string name)
        => (ConnectionListSql + "\nWHERE name = @name", new NpgsqlParameter("@name", name));

    internal static NpgsqlBatchCommand CreateLookupBatchCommand(string connectionId)
    {
        var (sql, parameter) = Guid.TryParse(connectionId, out var id) ? LookupById(id) : LookupByName(connectionId);
        var command = new NpgsqlBatchCommand(sql);
        command.Parameters.Add(parameter);
        return command;
    }

    public async Task<DataConnection?> GetConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await LookupAsync(LookupById(connectionId), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logConnectionRetrievalFailure(_logger, connectionId, ex);
            throw;
        }
    }

    public async Task<DataConnection?> GetConnectionByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Connection name cannot be null or empty", nameof(name));

        try
        {
            return await LookupAsync(LookupByName(name), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logConnectionNameRetrievalFailure(_logger, name, ex);
            throw;
        }
    }

    private async Task<DataConnection?> LookupAsync(
        (string Sql, NpgsqlParameter Parameter) lookup,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenLookupConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = lookup.Sql;
        command.Parameters.Add(lookup.Parameter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadDataConnection(reader) : null;
    }

    private const string ConnectionListSql = """
        SELECT connection_id, name, description, host, port, database_name, username,
               provider_name, ssl_required, ssl_mode, connection_string_encrypted, encryption_key_version,
               secret_ref, secret_type, created_at, updated_at, created_by, is_active,
               last_health_check, health_status
        FROM honua.data_connections
        """;

    public Task<IReadOnlyList<DataConnection>> GetActiveConnectionsAsync(CancellationToken cancellationToken = default)
        => ReadConnectionsAsync(ConnectionListSql + " WHERE is_active = true ORDER BY name", cancellationToken);

    private async Task<IReadOnlyList<DataConnection>> ReadConnectionsAsync(string sql, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();

            command.CommandText = sql;

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var connections = new List<DataConnection>();

            while (await reader.ReadAsync(cancellationToken))
            {
                connections.Add(ReadDataConnection(reader));
            }

            _logConnectionsRetrieved(_logger, connections.Count, null);
            return connections.AsReadOnly();
        }
        catch (Exception ex)
        {
            _logConnectionsRetrievalFailure(_logger, ex);
            throw;
        }
    }

    public async Task<DataConnection> UpdateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        EnsureValidConnection(connection);

        const string sql = """
            UPDATE honua.data_connections SET
                description = @description,
                host = @host,
                port = @port,
                database_name = @database_name,
                username = @username,
                provider_name = @provider_name,
                ssl_required = @ssl_required,
                ssl_mode = @ssl_mode,
                connection_string_encrypted = @connection_string_encrypted,
                encryption_key_version = @encryption_key_version,
                secret_ref = @secret_ref,
                secret_type = @secret_type,
                is_active = @is_active,
                last_health_check = @last_health_check,
                health_status = @health_status,
                updated_at = NOW()
            WHERE connection_id = @connection_id
            RETURNING name
            """;

        try
        {
            await using var dbConnection = await _connectionProvider.OpenConnectionAsync(cancellationToken);
            await using var command = dbConnection.CreateCommand();

            command.CommandText = sql;
            AddConnectionParameters(command, connection);
            command.Parameters.Add(new NpgsqlParameter("@last_health_check", connection.LastHealthCheck is { } checkedAt ? checkedAt : DBNull.Value));
            command.Parameters.Add(new NpgsqlParameter("@health_status", ToLowerString(connection.HealthStatus)));

            var updatedName = await command.ExecuteScalarAsync(cancellationToken);

            if (updatedName is not string connectionName)
            {
                // Deleted after the caller read it; the admin PUT answers 404, not 500.
                throw new ResourceNotFoundException($"Connection with ID {connection.ConnectionId} not found for update");
            }

            _dataSources.RetireConnection(connection.ConnectionId, connectionName);
            connection.Id = connection.ConnectionId.ToString("D");
            _logConnectionUpdated(_logger, connection.Name, connection.ConnectionId, null);

            return connection;
        }
        catch (Exception ex) when (!(ex is InvalidOperationException))
        {
            _logConnectionUpdateFailure(_logger, connection.Name, ex);
            throw;
        }
    }

    public async Task<bool> DeleteConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        const string sql = "DELETE FROM honua.data_connections WHERE connection_id = @connection_id RETURNING name";

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();

            command.CommandText = sql;
            command.Parameters.Add(new NpgsqlParameter("@connection_id", connectionId));

            var deletedName = await command.ExecuteScalarAsync(cancellationToken);

            if (deletedName is string connectionName)
            {
                _dataSources.RetireConnection(connectionId, connectionName);
                _logConnectionDeleted(_logger, connectionId, null);
                return true;
            }

            _logConnectionNotFoundForDeletion(_logger, connectionId, null);
            return false;
        }
        catch (Exception ex)
        {
            _logConnectionDeletionFailure(_logger, connectionId, ex);
            throw;
        }
    }

    public async Task<SecureConnectionDeleteResult> DeleteConnectionIfUnusedAsync(
        Guid connectionId,
        Func<CancellationToken, Task<int>>? countBoundLayersAsync = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Open a direct connection so waiting on FOR UPDATE behind an in-flight publish
            // does not retain a QueryConcurrencyGate slot required by metadata projection.
            await using var ownedConnection = new NpgsqlConnection(_connectionProvider.GetConnectionString());
            await ownedConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var ownedTransaction = await ownedConnection
                .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                .ConfigureAwait(false);

            var context = new GuardedDeleteContext(ownedTransaction, connectionId, countBoundLayersAsync);
            return await TryDeleteUnderLockAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logConnectionDeletionFailure(_logger, connectionId, ex);
            throw;
        }
    }

    private readonly record struct GuardedDeleteContext(
        DbTransaction Transaction,
        Guid ConnectionId,
        Func<CancellationToken, Task<int>>? CountBoundLayersAsync);

    private async Task<SecureConnectionDeleteResult> TryDeleteUnderLockAsync(
        GuardedDeleteContext context,
        CancellationToken cancellationToken)
    {
        var connectionName = await LockConnectionForDeleteAsync(
            context.Transaction, context.ConnectionId, cancellationToken).ConfigureAwait(false);
        if (connectionName is null)
        {
            await context.Transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            _logConnectionNotFoundForDeletion(_logger, context.ConnectionId, null);
            return new SecureConnectionDeleteResult(SecureConnectionDeleteStatus.NotFound);
        }

        var boundLayers = await CountBoundLayersUnderLockAsync(context, connectionName, cancellationToken).ConfigureAwait(false);
        if (boundLayers > 0)
        {
            await context.Transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new SecureConnectionDeleteResult(SecureConnectionDeleteStatus.InUse, boundLayers);
        }

        await DeleteLockedConnectionAsync(context.Transaction, context.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        await context.Transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);

        _dataSources.RetireConnection(context.ConnectionId, connectionName);
        _logConnectionDeleted(_logger, context.ConnectionId, null);
        return new SecureConnectionDeleteResult(SecureConnectionDeleteStatus.Deleted);
    }

    private async Task<int> CountBoundLayersUnderLockAsync(
        GuardedDeleteContext context,
        string connectionName,
        CancellationToken cancellationToken)
    {
        var persistedCount = await CountPersistedBoundLayersAsync(
            context.Transaction, (context.ConnectionId, connectionName), cancellationToken).ConfigureAwait(false);
        if (persistedCount > 0 || context.CountBoundLayersAsync is null)
        {
            return persistedCount;
        }

        return await context.CountBoundLayersAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> LockConnectionForDeleteAsync(
        DbTransaction transaction,
        Guid connectionId,
        CancellationToken cancellationToken)
    {
        // FOR UPDATE waits behind any in-flight layer publish's FOR KEY SHARE lock so the
        // bound-layer check below always observes storage bindings committed by that publish.
        const string sql = "SELECT name FROM honua.data_connections WHERE connection_id = @connection_id FOR UPDATE";
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.Add(new NpgsqlParameter("@connection_id", connectionId));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private async Task<int> CountPersistedBoundLayersAsync(
        DbTransaction transaction,
        (Guid Id, string Name) connectionKey,
        CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        const string existsSql = """
            SELECT to_regclass(@current_table) IS NOT NULL
               AND to_regclass(@bindings_table) IS NOT NULL
            """;
        await using (var existsCommand = connection.CreateCommand())
        {
            existsCommand.Transaction = transaction;
            existsCommand.CommandText = existsSql;
            existsCommand.Parameters.Add(new NpgsqlParameter("@current_table", MetadataCurrentTable));
            existsCommand.Parameters.Add(new NpgsqlParameter("@bindings_table", StorageBindingsIdxTable));
            if (await existsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return 0;
            }
        }

        var countSql = $"""
            SELECT COUNT(*)
            FROM {MetadataCurrentTable} c
            JOIN {StorageBindingsIdxTable} b
              ON b.environment = c.environment
             AND b.revision = c.revision
            WHERE lower(b.connection_id) IN (lower(@connection_id), lower(@connection_name))
            """;
        await using var countCommand = connection.CreateCommand();
        countCommand.Transaction = transaction;
#pragma warning disable S2077 // Table names are validated catalog identifiers from SchemaSearchPath.QualifyTable; values are parameterized.
        countCommand.CommandText = countSql;
#pragma warning restore S2077
        countCommand.Parameters.Add(new NpgsqlParameter("@connection_id", connectionKey.Id.ToString("D")));
        countCommand.Parameters.Add(new NpgsqlParameter("@connection_name", connectionKey.Name));
        var result = await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static async Task DeleteLockedConnectionAsync(
        DbTransaction transaction,
        Guid connectionId,
        CancellationToken cancellationToken)
    {
        const string sql = "DELETE FROM honua.data_connections WHERE connection_id = @connection_id";
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.Add(new NpgsqlParameter("@connection_id", connectionId));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TestConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        var connection = await GetConnectionAsync(connectionId, cancellationToken);
        if (connection == null)
        {
            _logConnectionNotFoundForTest(_logger, connectionId, null);
            return false;
        }
        return connection.IsActive;
    }

    public async Task<bool> UpdateHealthStatusAsync(Guid connectionId, ConnectionHealthStatus healthStatus, CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE honua.data_connections SET
                health_status = @health_status,
                last_health_check = NOW()
            WHERE connection_id = @connection_id
            """;

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();

            command.CommandText = sql;
            command.Parameters.Add(new NpgsqlParameter("@connection_id", connectionId));
            command.Parameters.Add(new NpgsqlParameter("@health_status", ToLowerString(healthStatus)));

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);

            if (rowsAffected > 0)
            {
                _logHealthStatusUpdated(_logger, connectionId, ToLowerString(healthStatus), null);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _logHealthStatusUpdateFailure(_logger, connectionId, ex);
            throw;
        }
    }

    private static void AddConnectionParameters(DbCommand command, DataConnection connection)
    {
        command.Parameters.Add(new NpgsqlParameter("@connection_id", connection.ConnectionId));
        command.Parameters.Add(new NpgsqlParameter("@name", connection.Name));
        command.Parameters.Add(new NpgsqlParameter("@description", (object?)connection.Description ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@host", connection.Host));
        command.Parameters.Add(new NpgsqlParameter("@port", connection.Port));
        command.Parameters.Add(new NpgsqlParameter("@database_name", connection.DatabaseName));
        command.Parameters.Add(new NpgsqlParameter("@username", connection.Username));
        command.Parameters.Add(new NpgsqlParameter("@provider_name", connection.NormalizedProvider));
        command.Parameters.Add(new NpgsqlParameter("@ssl_required", connection.SslRequired));
        command.Parameters.Add(new NpgsqlParameter("@ssl_mode", ToLowerString(connection.SslMode)));
        command.Parameters.Add(new NpgsqlParameter("@connection_string_encrypted", (object?)connection.ConnectionStringEncrypted ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@encryption_key_version", connection.EncryptionKeyVersion));
        command.Parameters.Add(new NpgsqlParameter("@secret_ref", (object?)connection.SecretRef ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@secret_type", (object?)connection.SecretType ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@created_by", connection.CreatedBy));
        command.Parameters.Add(new NpgsqlParameter("@is_active", connection.IsActive));
    }

    internal static DataConnection ReadDataConnection(DbDataReader reader)
    {
        return new DataConnection
        {
            Id = reader.GetGuid(0).ToString("D"),
            ConnectionId = reader.GetGuid(0),                // connection_id
            Name = reader.GetString(1),                      // name
            Description = reader.IsDBNull(2) ? null : reader.GetString(2), // description
            Host = reader.GetString(3),                      // host
            Port = reader.GetInt32(4),                       // port
            DatabaseName = reader.GetString(5),              // database_name
            Username = reader.GetString(6),                  // username
            Provider = reader.GetString(7),                  // provider_name
            SslRequired = reader.GetBoolean(8),              // ssl_required
            SslMode = ParseSslMode(reader.GetString(9)), // ssl_mode
            ConnectionStringEncrypted = reader.IsDBNull(10) ? null : (byte[])reader[10], // connection_string_encrypted
            IsEncrypted = !reader.IsDBNull(10),
            EncryptionKeyVersion = reader.GetInt32(11),      // encryption_key_version
            SecretRef = reader.IsDBNull(12) ? null : reader.GetString(12), // secret_ref
            SecretType = reader.IsDBNull(13) ? null : reader.GetString(13), // secret_type
            CreatedAt = reader.GetDateTime(14),              // created_at
            UpdatedAt = reader.GetDateTime(15),              // updated_at
            CreatedBy = reader.GetString(16),                // created_by
            IsActive = reader.GetBoolean(17),                // is_active
            LastHealthCheck = reader.IsDBNull(18) ? null : reader.GetDateTime(18), // last_health_check
            HealthStatus = reader.IsDBNull(19)
                ? ConnectionHealthStatus.Unknown
                : Enum.Parse<ConnectionHealthStatus>(reader.GetString(19), true) // health_status
        };
    }

    private static CoreSslMode ParseSslMode(string value) => value.ToLowerInvariant() switch
    {
        "disable" => CoreSslMode.Disable,
        "allow" => CoreSslMode.Allow,
        "prefer" => CoreSslMode.Prefer,
        "require" => CoreSslMode.Require,
        "verifyca" => CoreSslMode.VerifyCa,
        "verify-ca" => CoreSslMode.VerifyCa,
        "verifyfull" => CoreSslMode.VerifyFull,
        "verify-full" => CoreSslMode.VerifyFull,
        _ => throw new InvalidOperationException($"Unsupported SSL mode value '{value}' in secure connection registry.")
    };

    // Interface implementations that delegate to existing methods

    public async Task RegisterConnectionAsync(DataConnection connection)
    {
        await CreateConnectionAsync(connection);
    }

    public async Task<DataConnection?> GetConnectionAsync(string connectionId)
    {
        if (Guid.TryParse(connectionId, out var guid))
        {
            return await GetConnectionAsync(guid);
        }
        return null;
    }

    public async Task<IEnumerable<DataConnection>> GetAllConnectionsAsync()
        => await ReadConnectionsAsync(ConnectionListSql + " ORDER BY name", CancellationToken.None).ConfigureAwait(false);

    public async Task<bool> RemoveConnectionAsync(string connectionId)
    {
        if (Guid.TryParse(connectionId, out var guid))
        {
            return await DeleteConnectionAsync(guid);
        }
        return false;
    }

    public async Task<Dictionary<string, ConnectionHealthStatus>> TestAllConnectionsAsync()
    {
        var connections = await GetActiveConnectionsAsync();
        var results = new Dictionary<string, ConnectionHealthStatus>();

        foreach (var connection in connections)
        {
            results[connection.ConnectionId.ToString()] = connection.HealthStatus;
        }

        return results;
    }

    // Additional interface methods required by ISecureConnectionRegistry

    public async Task<DataConnection?> GetConnectionAsync(string connectionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
            return null;

        if (Guid.TryParse(connectionId, out var guid))
            return await GetConnectionAsync(guid, cancellationToken);

        // Fallback: try to find by name
        return await GetConnectionByNameAsync(connectionId, cancellationToken);
    }

    public async Task UpdateHealthStatusAsync(string connectionId, bool isHealthy, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
            return;

        if (Guid.TryParse(connectionId, out var guid))
        {
            var status = isHealthy ? ConnectionHealthStatus.Healthy : ConnectionHealthStatus.Unhealthy;
            await UpdateHealthStatusAsync(guid, status, cancellationToken);
        }
    }

    async Task<IEnumerable<DataConnection>> ISecureConnectionRegistry.GetActiveConnectionsAsync(CancellationToken cancellationToken)
    {
        return await GetActiveConnectionsAsync(cancellationToken).ConfigureAwait(false);
    }
}
