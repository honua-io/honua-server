// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.Postgres.Features.Security;

internal sealed class SecureConnectionResolver : ISecureConnectionResolver, IResolvedConnectionStringValidator
{
    private static readonly Action<ILogger, string, Exception?> _logConnectionNotFound =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1001), "Connection configuration '{ConnectionName}' not found");

    private static readonly Action<ILogger, Guid, Exception?> _logConnectionNotFoundById =
        LoggerMessage.Define<Guid>(LogLevel.Warning, new EventId(1002), "Connection configuration with ID {ConnectionId} not found");

    private static readonly Action<ILogger, string, Exception?> _logConnectionNotFoundOrInactive =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1003), "Connection '{ConnectionName}' not found or inactive");

    private static readonly Action<ILogger, string, Exception?> _logConnectionStringResolveFailed =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1005), "Failed to resolve connection string for health check of '{ConnectionName}'");

    private static readonly Action<ILogger, string, Exception?> _logHealthCheckError =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(1006), "Unexpected error during health check for connection '{ConnectionName}'");

    private static readonly Action<ILogger, int, Exception?> _logAvailableConnectionsRetrieved =
        LoggerMessage.Define<int>(LogLevel.Debug, new EventId(1007), "Retrieved {Count} available connection names");

    private static readonly Action<ILogger, Exception?> _logAvailableConnectionsError =
        LoggerMessage.Define(LogLevel.Error, new EventId(1008), "Failed to retrieve available connections");

    private static readonly Action<ILogger, string, Exception?> _logInactiveConnectionAttempt =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1009), "Attempted to resolve inactive connection '{ConnectionName}'");

    private static readonly Action<ILogger, string, Exception?> _logConnectionStringDecrypted =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1011), "Successfully decrypted connection string for '{ConnectionName}'");

    private static readonly Action<ILogger, string, Exception?> _logConnectionStringResolvedFromSecret =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1012), "Successfully resolved connection string from secret reference for '{ConnectionName}'");

    private static readonly Action<ILogger, string, string, string, Exception?> _logConnectionHostMismatch =
        LoggerMessage.Define<string, string, string>(LogLevel.Warning, new EventId(1013), "Connection string host '{ResolvedHost}' differs from configured host '{ConfiguredHost}' for connection '{ConnectionName}'");

    private static readonly Action<ILogger, int, int, string, Exception?> _logConnectionPortMismatch =
        LoggerMessage.Define<int, int, string>(LogLevel.Warning, new EventId(1014), "Connection string port {ResolvedPort} differs from configured port {ConfiguredPort} for connection '{ConnectionName}'");

    private static readonly Action<ILogger, string, Exception?> _logConnectionStringResolved =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(1015), "Successfully resolved connection string for '{ConnectionName}'");

    private static readonly Action<ILogger, string, Exception?> _logConnectionStringResolveFailure =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(1016), "Failed to resolve connection string for '{ConnectionName}'");

    private static readonly Action<ILogger, string, Exception?> _logHealthCheckSuccess =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1017), "Health check successful for connection '{ConnectionName}'");

    private static readonly Action<ILogger, string, object?, Exception?> _logHealthCheckUnexpectedResult =
        LoggerMessage.Define<string, object?>(LogLevel.Warning, new EventId(1018), "Health check query returned unexpected result for connection '{ConnectionName}': {Result}");

    private static readonly Action<ILogger, string, string, Exception?> _logHealthCheckFailed =
        LoggerMessage.Define<string, string>(LogLevel.Warning, new EventId(1019), "Health check failed for connection '{ConnectionName}': {Error}");

    private readonly ISecureConnectionRegistry _registry;
    private readonly IConnectionEncryptionService? _encryptionService;
    private readonly IRequestSecretReferenceResolver _secretResolver;
    private readonly ILogger<SecureConnectionResolver> _logger;
    // Optional: when present, health checks route to the per-provider driver so non-PostgreSQL connections
    // (MySQL, SQL Server, Oracle) are tested with the right ADO.NET provider instead of always via Npgsql.
    // Null when no driver registry is registered (e.g. minimal/unit-test composition) — falls back to Npgsql.
    private readonly Honua.Core.Features.Security.Abstractions.IConnectionDriverRegistry? _connectionDriverRegistry;
    // Optional: the operator's connection host policy, applied to every host the resolved connection
    // string names. Null in minimal compositions that register no policy.
    private readonly IConnectionHostAllowlist? _hostAllowlist;
    private readonly PostgresSchemaConfiguration _schemaConfiguration;
    private readonly ITenantContext? _tenantContext;

    internal TenantIsolationOptions? TenantIsolationOptions { get; init; }

    internal IImportedDataConnection? ImportedDataConnection { get; init; }

    public SecureConnectionResolver(
        ISecureConnectionRegistry registry,
        IConnectionEncryptionService? encryptionService,
        IRequestSecretReferenceResolver secretResolver,
        ILogger<SecureConnectionResolver> logger,
        Honua.Core.Features.Security.Abstractions.IConnectionDriverRegistry? connectionDriverRegistry = null,
        IConnectionHostAllowlist? hostAllowlist = null,
        PostgresSchemaConfiguration? schemaConfiguration = null,
        ITenantContext? tenantContext = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _encryptionService = encryptionService;
        _secretResolver = secretResolver ?? throw new ArgumentNullException(nameof(secretResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _connectionDriverRegistry = connectionDriverRegistry;
        _hostAllowlist = hostAllowlist;
        _schemaConfiguration = schemaConfiguration ?? new(
            PostgresSchemaConfiguration.DefaultMetadataSchema,
            PostgresSchemaConfiguration.DefaultDataSchema,
            [PostgresSchemaConfiguration.DefaultDataSchema, "public"]);
        _tenantContext = tenantContext;
    }

    public async Task<string> ResolveConnectionStringAsync(string connectionName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionName))
            throw new ArgumentException("Connection name cannot be null or empty", nameof(connectionName));

        var connection = await _registry.GetConnectionByNameAsync(connectionName, cancellationToken);
        if (connection == null)
        {
            _logConnectionNotFound(_logger, connectionName, null);
            throw new ResourceNotFoundException($"Connection configuration '{connectionName}' not found");
        }

        return await ResolveConnectionStringInternalAsync(connection, cancellationToken);
    }

    public async Task<string> ResolveConnectionStringAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        var connection = await _registry.GetConnectionAsync(connectionId.ToString(), cancellationToken);
        if (connection == null)
        {
            _logConnectionNotFoundById(_logger, connectionId, null);
            throw new ResourceNotFoundException($"Connection configuration with ID {connectionId} not found");
        }

        return await ResolveConnectionStringInternalAsync(connection, cancellationToken);
    }

    public async Task<string> ResolvePrivateSqlServerSecretAsync(DataConnection binding, CancellationToken cancellationToken = default)
    {
        var current = await _registry.GetConnectionAsync(binding.ConnectionId.ToString(), cancellationToken);
        if (current is not { IsActive: true, ConnectionStringEncrypted: null } || current.ConnectionId != binding.ConnectionId ||
            current.NormalizedProvider != Honua.Core.Features.FeatureStore.Domain.DataProviderNames.SqlServer ||
            !string.Equals(current.SecretType, "aws", StringComparison.OrdinalIgnoreCase) ||
            current.SecretRef?.StartsWith("aws:secretsmanager:", StringComparison.OrdinalIgnoreCase) != true ||
            !string.Equals(current.SecretRef, binding.SecretRef, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(ConnectionSecretResolvers.AwsSecretsManagerResolver.PrivateEndpointHost))
        {
            throw new InvalidOperationException("A bound SQL Server secret and private Secrets Manager endpoint are required.");
        }
        return await ResolveConnectionStringInternalAsync(current, cancellationToken);
    }

    public async Task<bool> TestConnectionHealthAsync(string connectionName, CancellationToken cancellationToken = default)
        => (await DiagnoseConnectionAsync(connectionName, cancellationToken).ConfigureAwait(false)).IsHealthy;

    public async Task<ConnectionTestOutcome> DiagnoseConnectionAsync(string connectionName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionName))
            throw new ArgumentException("Connection name cannot be null or empty", nameof(connectionName));

        try
        {
            var connection = await _registry.GetConnectionByNameAsync(connectionName, cancellationToken);
            if (connection == null || !connection.IsActive)
            {
                _logConnectionNotFoundOrInactive(_logger, connectionName, null);
                return ConnectionTestOutcome.Failed(ConnectionFailureReason.Inactive);
            }

            return await ProbeConnectionAsync(connection, connectionName, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Outer guard for registry-lookup failures (not covered by the inner try): health-check
            // probe semantics — any failure means "unhealthy", not an exception the caller should handle.
            _logHealthCheckError(_logger, connectionName, ex);
            return ConnectionTestOutcome.Failed(ConnectionFailureReason.Unknown);
        }
    }

    private async Task<ConnectionTestOutcome> ProbeConnectionAsync(
        DataConnection connection,
        string connectionName,
        CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = await ResolveConnectionStringInternalAsync(connection, cancellationToken);
            return await TestActualConnectionAsync(connectionString, connection, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Resolution/probe failure for this specific connection: log, persist the unhealthy
            // status so it surfaces in the registry, and report why rather than throwing.
            _logConnectionStringResolveFailed(_logger, connectionName, ex);

            await _registry.UpdateHealthStatusAsync(connection.ConnectionId.ToString(), false, cancellationToken);
            return ConnectionTestOutcome.Failed(ex is DataConnectionUnusableException unusable
                ? unusable.Reason
                : ConnectionFailureReason.Unknown);
        }
    }

    public async Task<IReadOnlyList<string>> GetAvailableConnectionsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var connections = await _registry.GetActiveConnectionsAsync(cancellationToken);
            var connectionNames = connections.Select(c => c.Name).ToArray();

            _logAvailableConnectionsRetrieved(_logger, connectionNames.Length, null);
            return connectionNames;
        }
        catch (Exception ex)
        {
            _logAvailableConnectionsError(_logger, ex);
            throw;
        }
    }

    private async Task<string> ResolveConnectionStringInternalAsync(DataConnection connection, CancellationToken cancellationToken)
    {
        EnsureCallerScopeAuthorized(connection);

        // Check if connection is active
        if (!connection.IsActive)
        {
            _logInactiveConnectionAttempt(_logger, connection.Name, null);

            throw new DataConnectionInactiveException($"Connection '{connection.Name}' is inactive");
        }

        try
        {
            var connectionString = await ReadConnectionStringAsync(connection, cancellationToken).ConfigureAwait(false);

            try
            {
                await ValidateConnectionStringAsync(connection, connectionString, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new DataConnectionUnusableException(ConnectionFailureReason.SecurityPolicy, ResolveFailureMessage(connection), ex);
            }

            _logConnectionStringResolved(_logger, connection.Name, null);
            return connectionString;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception ex) when (connection.NormalizedProvider == Honua.Core.Features.FeatureStore.Domain.DataProviderNames.SqlServer &&
            ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logConnectionStringResolveFailure(_logger, connection.Name, null);
            var reason = ex is DataConnectionUnusableException unusable
                ? unusable.Reason
                : ConnectionFailureReason.CredentialsUnreadable;
            throw new DataConnectionUnusableException(reason, "The SQL Server connection settings could not be resolved.", innerException: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logConnectionStringResolveFailure(_logger, connection.Name, ex);
            if (ex is DataConnectionUnusableException)
            {
                throw;
            }

            throw new DataConnectionUnusableException(ConnectionFailureReason.CredentialsUnreadable, ResolveFailureMessage(connection), ex);
        }
    }

    private static string ResolveFailureMessage(DataConnection connection)
        => $"Failed to resolve connection string for '{connection.Name}'.";

    private async Task<string> ReadConnectionStringAsync(DataConnection connection, CancellationToken cancellationToken)
    {
        if (connection.ConnectionId == ManagedDataConnection.Id && string.IsNullOrWhiteSpace(connection.SecretRef))
        {
            var current = await TryResolveManagedImportConnectionStringAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(current))
            {
                return current;
            }
        }

        var connectionString = await ReadStoredConnectionStringAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"Resolved connection string for '{connection.Name}' is null or empty");
        }

        return connectionString;
    }

    private async Task<string> ReadStoredConnectionStringAsync(DataConnection connection, CancellationToken cancellationToken)
    {
        if (connection.ConnectionStringEncrypted != null)
        {
            var encryptionService = _encryptionService ?? throw new InvalidOperationException(
                "The saved-connection encryption provider is not configured.");
            var decrypted = await encryptionService.DecryptConnectionStringAsync(
                connection.ConnectionId,
                connection.ConnectionStringEncrypted,
                connection.EncryptionKeyVersion);
            _logConnectionStringDecrypted(_logger, connection.Name, null);
            return decrypted;
        }

        if (!string.IsNullOrWhiteSpace(connection.SecretRef))
        {
            // The stored reference originated in a request, so it is resolved under the operator
            // policy as a whole-string reference.
            var resolved = await _secretResolver.ResolveDataConnectionSecretAsync(connection.SecretRef, cancellationToken);
            var applied = StoredSslModeApplier.Apply(connection, resolved);
            _logConnectionStringResolvedFromSecret(_logger, connection.Name, null);
            return applied;
        }

        throw new InvalidOperationException($"Connection '{connection.Name}' has neither encrypted credentials nor secret reference");
    }

    private async Task<string?> TryResolveManagedImportConnectionStringAsync(
        DataConnection connection,
        CancellationToken cancellationToken)
    {
        if (ImportedDataConnection is null)
        {
            return null;
        }

        string? current;
        try
        {
            current = await ImportedDataConnection.ResolveConnectionStringAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Fall back to the stored encrypted copy if live server resolution is unavailable.
            return null;
        }

        if (string.IsNullOrWhiteSpace(current))
        {
            return null;
        }

        try
        {
            var builder = new NpgsqlConnectionStringBuilder(current);
            var sameDatabase =
                string.Equals(builder.Host, connection.Host, StringComparison.OrdinalIgnoreCase)
                && builder.Port == connection.Port
                && string.Equals(builder.Database, connection.DatabaseName, StringComparison.Ordinal);
            return sameDatabase ? current : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public string ApplyStoredSslMode(DataConnection connection, string connectionString)
        => StoredSslModeApplier.Apply(connection, connectionString);

    public async Task ValidateConnectionStringAsync(
        DataConnection connection,
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var normalizedProvider = Honua.Core.Features.FeatureStore.Domain.DataProviderNames.Normalize(connection.Provider);
        var isPostgresFamily =
            normalizedProvider == Honua.Core.Features.FeatureStore.Domain.DataProviderNames.Postgis
            || normalizedProvider == Honua.Core.Features.FeatureStore.Domain.DataProviderNames.PostgreSql
            || normalizedProvider == Honua.Core.Features.FeatureStore.Domain.DataProviderNames.Redshift;

        if (isPostgresFamily)
        {
            await ValidatePostgresConnectionStringAsync(connection, connectionString, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await ValidateProviderConnectionStringAsync(connection, connectionString, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task ValidatePostgresConnectionStringAsync(
        DataConnection connection,
        string connectionString,
        CancellationToken cancellationToken)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            ValidatePostgresBuilderSettings(connection, builder);
            EnsurePostgresHostMatches(connection, builder.Host);
            EnsureDeclaredPortMatches(connection, builder.Port);

            await EnsureResolvedHostsPermittedAsync(builder.Host, connection.Name, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                $"Invalid connection string format for '{connection.Name}'.",
                ex);
        }
    }

    private void ValidatePostgresBuilderSettings(DataConnection connection, NpgsqlConnectionStringBuilder builder)
    {
        if (!_schemaConfiguration.IsAllowedSearchPath(builder.SearchPath))
        {
            throw new InvalidOperationException("Connection search path must contain only configured operational schemas.");
        }

        // Only the endpoint, credential, TLS-mode and tuning keywords are honoured; a
        // keyword that loads files, relaxes certificate checks or passes startup options
        // is refused whichever storage path supplied the string.
        var disallowedKeyword = PostgresConnectionKeywordPolicy.FindDisallowedKeyword(builder);
        if (disallowedKeyword is not null)
        {
            throw new InvalidOperationException(
                $"Connection '{connection.Name}' uses connection string keyword '{disallowedKeyword}', which is not permitted.");
        }

        var resolvedSslMode = MapSslMode(builder.SslMode);
        if (!DataConnection.IsSslModeCompatibleWithRequirement(resolvedSslMode, connection.SslRequired))
        {
            throw new InvalidOperationException(
                $"Connection '{connection.Name}' requires SSL but the resolved connection string allows plaintext fallback");
        }

        EnsureSslModeStrength(connection, resolvedSslMode);
    }

    private void EnsurePostgresHostMatches(DataConnection connection, string? resolvedHost)
    {
        var hasDeclaredHost = HasDeclaredHost(connection);
        var resolvedHosts = PostgresConnectionKeywordPolicy.SplitHosts(resolvedHost);
        if (resolvedHosts.Count == 0)
        {
            if (hasDeclaredHost)
            {
                _logConnectionHostMismatch(_logger, resolvedHost ?? string.Empty, connection.Host, connection.Name, null);
                throw new InvalidOperationException(
                    $"Connection '{connection.Name}' resolved host does not match configured host.");
            }

            throw new InvalidOperationException("The resolved connection string names no network host.");
        }

        if (hasDeclaredHost && !string.Equals(resolvedHost, connection.Host, StringComparison.OrdinalIgnoreCase))
        {
            _logConnectionHostMismatch(_logger, resolvedHost!, connection.Host, connection.Name, null);
            throw new InvalidOperationException(
                $"Connection '{connection.Name}' resolved host does not match configured host.");
        }
    }

    private async Task ValidateProviderConnectionStringAsync(
        DataConnection connection,
        string connectionString,
        CancellationToken cancellationToken)
    {
        var policy = _connectionDriverRegistry?.Find(connection.Provider) as ISecureConnectionStringPolicy
            ?? throw new InvalidOperationException("The connection provider has no secure connection string policy.");
        var security = InspectProviderConnectionString(policy, connection.Name, connectionString);

        if (connection.SslRequired && !security.RequiresTls)
        {
            throw new InvalidOperationException("The resolved connection string allows plaintext fallback.");
        }

        EnsureSslModeStrength(connection, security.ResolvedSslMode);

        if (security.Hosts.Count == 0)
        {
            throw new InvalidOperationException("The resolved connection string names no network host.");
        }

        EnsureProviderHostsMatch(connection, policy, security.Hosts);
        EnsureDeclaredPortMatches(connection, security.Port);

        foreach (var host in security.Hosts)
        {
            await EnsureResolvedHostsPermittedAsync(host, connection.Name, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ConnectionStringSecurity InspectProviderConnectionString(
        ISecureConnectionStringPolicy policy,
        string connectionName,
        string connectionString)
    {
        try
        {
            return policy.InspectConnectionString(connectionString);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                $"Invalid connection string format for '{connectionName}'.",
                ex);
        }
    }

    private void EnsureProviderHostsMatch(
        DataConnection connection,
        ISecureConnectionStringPolicy policy,
        IReadOnlyList<string> resolvedHosts)
    {
        if (!HasDeclaredHost(connection))
        {
            return;
        }

        foreach (var resolvedHost in resolvedHosts)
        {
            if (!policy.MatchesDeclaredHost(connection.Host, resolvedHost))
            {
                _logConnectionHostMismatch(_logger, resolvedHost, connection.Host, connection.Name, null);
                throw new InvalidOperationException(
                    $"Connection '{connection.Name}' resolved host does not match configured host.");
            }
        }
    }

    // Host/port match is a tamper check: when the connection owner declared a host/port,
    // the resolved connection string must agree with it. For secret-reference connections
    // where the caller omitted host, the neutral placeholder means no host was declared.
    private static bool HasDeclaredHost(DataConnection connection)
        => !string.IsNullOrWhiteSpace(connection.Host)
            && !string.Equals(connection.Host, DataConnection.SecretReferenceMetadataPlaceholder, StringComparison.Ordinal);

    private static void EnsureSslModeStrength(DataConnection connection, CoreSslMode resolvedSslMode)
    {
        if (connection.SslMode >= CoreSslMode.Require && resolvedSslMode < connection.SslMode)
        {
            throw new InvalidOperationException(
                $"Connection '{connection.Name}' requires SSL mode '{connection.SslMode}' but the resolved connection string specifies '{resolvedSslMode}'.");
        }
    }

    private void EnsureDeclaredPortMatches(DataConnection connection, int? resolvedPort)
    {
        if (connection.Port != 0 && resolvedPort != connection.Port)
        {
            _logConnectionPortMismatch(_logger, resolvedPort ?? 0, connection.Port, connection.Name, null);
            throw new InvalidOperationException(
                $"Connection '{connection.Name}' resolved port does not match configured port.");
        }
    }

    private async Task EnsureResolvedHostsPermittedAsync(string? hostList, string connectionName, CancellationToken cancellationToken)
    {
        if (_hostAllowlist is null || !_hostAllowlist.IsEnforced)
        {
            return;
        }

        var hosts = PostgresConnectionKeywordPolicy.SplitHosts(hostList);
        if (hosts.Count == 0)
        {
            throw new InvalidOperationException(
                $"Connection '{connectionName}' resolved host is not permitted by the connection host policy.");
        }

        foreach (var host in hosts)
        {
            var decision = await _hostAllowlist.EvaluateAsync(host, cancellationToken).ConfigureAwait(false);
            if (!decision.IsAllowed)
            {
                throw new InvalidOperationException(
                    $"Connection '{connectionName}' resolved host is not permitted by the connection host policy.");
            }
        }
    }

    private static Honua.Core.Features.Security.Domain.SslMode MapSslMode(Npgsql.SslMode sslMode)
        => sslMode switch
        {
            Npgsql.SslMode.Disable => Honua.Core.Features.Security.Domain.SslMode.Disable,
            Npgsql.SslMode.Allow => Honua.Core.Features.Security.Domain.SslMode.Allow,
            Npgsql.SslMode.Prefer => Honua.Core.Features.Security.Domain.SslMode.Prefer,
            Npgsql.SslMode.Require => Honua.Core.Features.Security.Domain.SslMode.Require,
            Npgsql.SslMode.VerifyCA => Honua.Core.Features.Security.Domain.SslMode.VerifyCa,
            Npgsql.SslMode.VerifyFull => Honua.Core.Features.Security.Domain.SslMode.VerifyFull,
            _ => throw new InvalidOperationException($"Unsupported Npgsql SSL mode '{sslMode}'.")
        };

    private async Task<ConnectionTestOutcome> TestActualConnectionAsync(string connectionString, DataConnection connection, CancellationToken cancellationToken)
    {
        var outcome = await ProbeAsync(connectionString, connection, cancellationToken).ConfigureAwait(false);
        if (outcome.IsHealthy)
        {
            _logHealthCheckSuccess(_logger, connection.Name, null);
        }
        else
        {
            _logHealthCheckUnexpectedResult(_logger, connection.Name, outcome.FailureReason, null);
        }

        await _registry.UpdateHealthStatusAsync(connection.ConnectionId.ToString(), outcome.IsHealthy, cancellationToken);
        return outcome;
    }

    private async Task<ConnectionTestOutcome> ProbeAsync(string connectionString, DataConnection connection, CancellationToken cancellationToken)
    {
        // Provider-aware path: route to the engine driver (MySQL/SQL Server/Oracle/PostgreSQL) so the probe
        // opens the right ADO.NET provider for this connection's engine instead of always speaking Npgsql.
        switch (_connectionDriverRegistry?.Find(connection.Provider))
        {
            case IConnectionDiagnosingDriver diagnosingDriver:
                return await diagnosingDriver.DiagnoseConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false);
            case { } driver:
                var status = await driver.TestConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false);
                return status == ConnectionHealthStatus.Healthy
                    ? ConnectionTestOutcome.Healthy
                    : ConnectionTestOutcome.Failed(ConnectionFailureReason.Unknown);
        }

        try
        {
            await using var testConnection = new NpgsqlConnection(connectionString);
            await testConnection.OpenAsync(cancellationToken);

            await using var command = testConnection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.CommandTimeout = 5;
            var result = await command.ExecuteScalarAsync(cancellationToken);

            return result?.ToString() == "1"
                ? ConnectionTestOutcome.Healthy
                : ConnectionTestOutcome.Failed(ConnectionFailureReason.Unknown);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Connection probe failure: log and report why rather than throwing; this is a
            // health-check helper, not a query path.
            _logHealthCheckFailed(_logger, connection.Name, ex.GetType().Name, ex);
            return ConnectionTestOutcome.Failed(PostgresConnectionFailureClassifier.Classify(ex));
        }
    }

    private void EnsureCallerScopeAuthorized(DataConnection connection)
    {
        var jobScope = JobSecurityScope.Current;
        var callerTenantId = !string.IsNullOrWhiteSpace(jobScope?.Submitter?.TenantId)
            ? jobScope.Submitter.TenantId
            : _tenantContext?.TenantId;
        var connectionTenantId = ResolveConnectionTenantId(connection);

        // A tenant-scoped connection may only be resolved within that exact tenant.
        if (!string.IsNullOrWhiteSpace(connectionTenantId))
        {
            if (!string.Equals(callerTenantId, connectionTenantId, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException(
                    $"Connection '{connection.Name}' is not accessible in the active tenant scope.");
            }
        }
        else if (IsTenantBoundCaller(jobScope))
        {
            // Platform (unscoped) connections must not be resolved by tenant-bound callers.
            throw new UnauthorizedAccessException(
                $"Connection '{connection.Name}' is not accessible in the active tenant scope.");
        }

        // Enforce optional caller/owner restriction when executing inside a job security scope.
        if (jobScope?.Submitter is { } submitter
            && connection.Properties.TryGetValue("ownerPrincipalId", out var ownerRaw)
            && ownerRaw is string ownerPrincipalId
            && !string.IsNullOrWhiteSpace(ownerPrincipalId))
        {
            var callerPrincipal = submitter.OwnerActorId ?? submitter.PrincipalId;
            if (!string.Equals(callerPrincipal, ownerPrincipalId, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException(
                    $"Connection '{connection.Name}' is not accessible to the job submitter.");
            }
        }
    }

    private bool IsTenantBoundCaller(JobSecurityScopeState? jobScope)
    {
        if (TenantIsolationOptions is { Enabled: false })
        {
            return false;
        }

        if (_tenantContext?.Source == TenantContextSource.Claim
            && !string.IsNullOrWhiteSpace(_tenantContext.TenantId))
        {
            return true;
        }

        var submitter = jobScope?.Submitter;
        if (submitter is null || string.IsNullOrWhiteSpace(submitter.TenantId))
        {
            return false;
        }

        if (TenantIsolationOptions is { Enabled: true })
        {
            return !HasMultiTenantAdminRole(submitter, TenantIsolationOptions);
        }

        return _tenantContext?.Source != TenantContextSource.Default;
    }

    private static bool HasMultiTenantAdminRole(JobSecurityContext submitter, TenantIsolationOptions options)
    {
        var roleClaimType = string.IsNullOrWhiteSpace(submitter.RoleClaimType)
            ? ClaimTypes.Role
            : submitter.RoleClaimType;
        return submitter.Claims.Any(claim =>
            (string.Equals(claim.Type, roleClaimType, StringComparison.OrdinalIgnoreCase)
                || string.Equals(claim.Type, "roles", StringComparison.OrdinalIgnoreCase))
            && options.MultiTenantAdminRoles.Any(role =>
                !string.IsNullOrWhiteSpace(role) && string.Equals(claim.Value, role, StringComparison.Ordinal)));
    }

    private static string? ResolveConnectionTenantId(DataConnection connection)
    {
        if (!string.IsNullOrWhiteSpace(connection.TenantId))
        {
            return connection.TenantId;
        }

        if (connection.Properties.TryGetValue("tenantId", out var raw) && raw is string tenant && !string.IsNullOrWhiteSpace(tenant))
        {
            return tenant;
        }

        if (connection.Properties.TryGetValue("TenantId", out var pascalRaw) && pascalRaw is string pascalTenant && !string.IsNullOrWhiteSpace(pascalTenant))
        {
            return pascalTenant;
        }

        return null;
    }
}
