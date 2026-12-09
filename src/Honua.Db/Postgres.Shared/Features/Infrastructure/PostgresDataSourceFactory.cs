// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal static class PostgresDataSourceFactory
{
    // Every data source this factory builds, held weakly so tracking never extends a data
    // source's lifetime. ReleasePooledConnections enumerates it to clear each pool.
    private static readonly ConditionalWeakTable<NpgsqlDataSource, object?> BuiltDataSources = new();

    public static NpgsqlDataSource Create(string connectionString, IConfiguration configuration, bool schemaHeadersEnabled)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var limits = ResolveConnectionLimits(configuration);
        var defaultSchema = configuration["Database:Schema"];
        var sessionSettingsMode = DatabaseSessionSettingsOptions.ResolveMode(configuration);
        return Create(connectionString, schemaHeadersEnabled, limits, defaultSchema, sessionSettingsMode);
    }

    public static ConnectionLimits ResolveConnectionLimits(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var limits = new ConnectionLimits();
        var section = configuration.GetSection($"{LimitsOptions.SectionName}:Connections");

        limits.MaxConcurrentQueries = ReadInt(section, nameof(ConnectionLimits.MaxConcurrentQueries), limits.MaxConcurrentQueries);
        limits.MaxConnectionPoolSize = ReadInt(section, nameof(ConnectionLimits.MaxConnectionPoolSize), limits.MaxConnectionPoolSize);
        limits.MinConnectionPoolSize = ReadInt(section, nameof(ConnectionLimits.MinConnectionPoolSize), limits.MinConnectionPoolSize);
        limits.ConnectionIdleLifetimeSeconds = ReadInt(section, nameof(ConnectionLimits.ConnectionIdleLifetimeSeconds), limits.ConnectionIdleLifetimeSeconds);
        limits.ConnectionPruningIntervalSeconds = ReadInt(section, nameof(ConnectionLimits.ConnectionPruningIntervalSeconds), limits.ConnectionPruningIntervalSeconds);
        limits.CredentialUnwrapReuseSeconds = ReadInt(section, nameof(ConnectionLimits.CredentialUnwrapReuseSeconds), limits.CredentialUnwrapReuseSeconds);
        limits.ConnectionLifetimeSeconds = ReadInt(section, nameof(ConnectionLimits.ConnectionLifetimeSeconds), limits.ConnectionLifetimeSeconds);
        limits.CommandTimeoutSeconds = ReadInt(section, nameof(ConnectionLimits.CommandTimeoutSeconds), limits.CommandTimeoutSeconds);
        limits.BufferSizeBytes = ReadInt(section, nameof(ConnectionLimits.BufferSizeBytes), limits.BufferSizeBytes);
        limits.RequestTimeout = ReadTimeSpan(section, nameof(ConnectionLimits.RequestTimeout), limits.RequestTimeout);
        limits.Multiplexing = section[nameof(ConnectionLimits.Multiplexing)] ?? limits.Multiplexing;
        limits.ConnectionAcquisitionTimeoutSeconds = ReadInt(section, nameof(ConnectionLimits.ConnectionAcquisitionTimeoutSeconds), limits.ConnectionAcquisitionTimeoutSeconds);
        limits.AdaptiveConcurrencyEnabled = ReadBool(section, nameof(ConnectionLimits.AdaptiveConcurrencyEnabled), limits.AdaptiveConcurrencyEnabled);
        limits.AdaptiveConcurrencyMinQueries = ReadInt(section, nameof(ConnectionLimits.AdaptiveConcurrencyMinQueries), limits.AdaptiveConcurrencyMinQueries);
        limits.AdaptiveConcurrencyInitialQueries = ReadInt(section, nameof(ConnectionLimits.AdaptiveConcurrencyInitialQueries), limits.AdaptiveConcurrencyInitialQueries);
        limits.AdaptiveConcurrencyMaxQueries = ReadInt(section, nameof(ConnectionLimits.AdaptiveConcurrencyMaxQueries), limits.AdaptiveConcurrencyMaxQueries);
        limits.AdaptiveConcurrencyTargetDurationMs = ReadInt(section, nameof(ConnectionLimits.AdaptiveConcurrencyTargetDurationMs), limits.AdaptiveConcurrencyTargetDurationMs);
        limits.AdaptiveConcurrencyUpdateIntervalMs = ReadInt(section, nameof(ConnectionLimits.AdaptiveConcurrencyUpdateIntervalMs), limits.AdaptiveConcurrencyUpdateIntervalMs);
        limits.LockTimeout = ReadTimeSpan(section, nameof(ConnectionLimits.LockTimeout), limits.LockTimeout);
        limits.StatementTimeout = ReadTimeSpan(section, nameof(ConnectionLimits.StatementTimeout), limits.StatementTimeout);
        limits.IdleInTransactionTimeout = ReadTimeSpan(section, nameof(ConnectionLimits.IdleInTransactionTimeout), limits.IdleInTransactionTimeout);
        ThrowIfSessionTimeoutsInvalid(limits);

        var isLambda = ControlPlaneEventHandlerHost.IsLambda(configuration);
        if (isLambda)
        {
            ApplyLambdaDefaults(limits, section);
        }

        var isExecutionWorker = !string.IsNullOrWhiteSpace(configuration[ExecutionWorkerOperationIdVariable]);
        if (isExecutionWorker)
        {
            ApplyExecutionWorkerDefaults(limits, section);
        }

        if (!isLambda && !isExecutionWorker)
        {
            DeploymentConnectionPoolSizing.Apply(limits, section, configuration);
        }

        return limits;
    }

    // A Lambda instance is frozen between invocations, so Npgsql never prunes below
    // MinPoolSize. The long-lived defaults (min 20, max 200, idle 600s) clamp the floor
    // up to the cap (honua-iac sets only the cap; the 4 KB environment budget has no room
    // for the floor). Every warm API instance then holds its whole pool, and a host that
    // sets nothing inherits 200 per pool. One Lambda invocation serves one request, so an
    // unset cap is a small ceiling. Leave an explicit operator value alone.
    private static void ApplyLambdaDefaults(ConnectionLimits limits, IConfigurationSection section)
    {
        if (string.IsNullOrWhiteSpace(section[nameof(ConnectionLimits.MaxConnectionPoolSize)]))
        {
            limits.MaxConnectionPoolSize = LambdaUnsetMaxConnectionPoolSize;
        }

        if (string.IsNullOrWhiteSpace(section[nameof(ConnectionLimits.MaxConcurrentQueries)]))
        {
            limits.MaxConcurrentQueries = LambdaUnsetMaxConnectionPoolSize;
        }

        if (string.IsNullOrWhiteSpace(section[nameof(ConnectionLimits.MinConnectionPoolSize)]))
        {
            limits.MinConnectionPoolSize = 0;
        }

        if (string.IsNullOrWhiteSpace(section[nameof(ConnectionLimits.ConnectionIdleLifetimeSeconds)]))
        {
            limits.ConnectionIdleLifetimeSeconds = Math.Max(
                LambdaIdleConnectionLifetimeSeconds,
                limits.ConnectionPruningIntervalSeconds);
        }

        // Idle pruning cannot keep a pooled connection inside the RDS Proxy idle-client
        // timeout: it is sample-based (it closes only after the idle lifetime has fully
        // elapsed) and its timer does not run while the sandbox is frozen. The proxy then
        // closes the client socket first, and the next request that borrows it fails with
        // EndOfStreamException. Npgsql checks Connection Lifetime against the wall clock at
        // checkout, so it holds across freezes.
        if (string.IsNullOrWhiteSpace(section[nameof(ConnectionLimits.ConnectionLifetimeSeconds)]))
        {
            limits.ConnectionLifetimeSeconds = LambdaConnectionLifetimeSeconds;
        }
    }

    // A single-job execution worker runs one job and exits, so the serving host's defaults
    // (min 20, max 200) would hold twenty connections per launched job.
    private static void ApplyExecutionWorkerDefaults(ConnectionLimits limits, IConfigurationSection section)
    {
        if (string.IsNullOrWhiteSpace(section[nameof(ConnectionLimits.MaxConnectionPoolSize)]))
        {
            limits.MaxConnectionPoolSize = ExecutionWorkerUnsetMaxConnectionPoolSize;
        }

        if (string.IsNullOrWhiteSpace(section[nameof(ConnectionLimits.MaxConcurrentQueries)]))
        {
            limits.MaxConcurrentQueries = Math.Min(limits.MaxConcurrentQueries, limits.MaxConnectionPoolSize);
        }

        if (string.IsNullOrWhiteSpace(section[nameof(ConnectionLimits.MinConnectionPoolSize)]))
        {
            limits.MinConnectionPoolSize = 0;
        }
    }

    internal const string ExecutionWorkerOperationIdVariable = "HONUA_OPERATION_ID";

    internal const int ExecutionWorkerUnsetMaxConnectionPoolSize = 8;

    internal const int LambdaIdleConnectionLifetimeSeconds = 60;

    // On Lambda the pooled connection lifetime stays under the RDS Proxy idle-client timeout so a handed-out connection is not one the proxy has already closed.
    internal const int LambdaConnectionLifetimeSeconds = 45;

    internal const int LambdaUnsetMaxConnectionPoolSize = 4;

    internal const int DefaultMaxAutoPrepare = 128;

    internal const int DefaultAutoPrepareMinUsages = 2;

    public static NpgsqlDataSource Create(
        string connectionString,
        bool schemaHeadersEnabled,
        ConnectionLimits limits,
        string? defaultSchema = null,
        DatabaseSessionSettingsMode sessionSettingsMode = DatabaseSessionSettingsMode.Connection,
        bool releaseSessionOnClose = false)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        Configure(builder, schemaHeadersEnabled, limits, defaultSchema, sessionSettingsMode, releaseSessionOnClose);
        return Track(builder.Build());
    }

    // Bound sources use connection-level session settings. Their role is not the primary database role configured for role-defaults.
    public static NpgsqlDataSource CreateForBoundSource(
        string connectionString,
        ConnectionLimits limits,
        bool releaseSessionOnClose = false)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        var sourceOptions = builder.ConnectionStringBuilder.Options;
        Configure(builder, schemaHeadersEnabled: false, limits, releaseSessionOnClose: releaseSessionOnClose);
        if (!string.IsNullOrWhiteSpace(sourceOptions) &&
            !string.Equals(sourceOptions, builder.ConnectionStringBuilder.Options, StringComparison.Ordinal))
        {
            // Multiplexing supplies common timeouts as startup options. Retain
            // source options such as search_path, with configured limits last.
            builder.ConnectionStringBuilder.Options = $"{sourceOptions} {builder.ConnectionStringBuilder.Options}";
        }

        return Track(builder.Build());
    }

    public static int ReleasePooledConnections()
    {
        var cleared = 0;
        foreach (var (dataSource, _) in BuiltDataSources)
        {
            try
            {
                dataSource.Clear();
                cleared++;
            }
            catch (ObjectDisposedException)
            {
                // Disposed data sources hold no connections; nothing to release.
            }
        }

        NpgsqlConnection.ClearAllPools();
        return cleared;
    }

    private static NpgsqlDataSource Track(NpgsqlDataSource dataSource)
    {
        BuiltDataSources.AddOrUpdate(dataSource, null);
        return dataSource;
    }

    // A source that applies session settings with SET is unpooled on Lambda, because that SET pins an RDS Proxy backend and a frozen Lambda never prunes its pool.
    public static void Configure(
        NpgsqlDataSourceBuilder builder,
        bool schemaHeadersEnabled,
        ConnectionLimits limits,
        string? defaultSchema = null,
        DatabaseSessionSettingsMode sessionSettingsMode = DatabaseSessionSettingsMode.Connection,
        bool releaseSessionOnClose = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(limits);

        var connectionStringBuilder = builder.ConnectionStringBuilder;

        connectionStringBuilder.Pooling = true;

        // Retain the password in the string exposed by NpgsqlDataSource.ConnectionString
        // (surfaced through IDatabaseConnectionProvider.GetConnectionString()). The post-import
        // canonical-snapshot refresh and layer-publish materialize paths take that string and
        // open a *fresh* NpgsqlConnection from it. Npgsql strips the password by default
        // (Persist Security Info=false), so those fresh connections failed SCRAM auth with
        // "No password has been provided but the backend requires one (in SASL/SCRAM-SHA-256)",
        // and every import into a published table failed its snapshot refresh. This does NOT weaken auth:
        // the backend still requires the password; it only stops Npgsql from redacting it from
        // the string handed back to code that must reconnect.
        connectionStringBuilder.PersistSecurityInfo = true;

        if (limits.MaxConnectionPoolSize > 0)
        {
            connectionStringBuilder.MaxPoolSize = limits.MaxConnectionPoolSize;
        }

        connectionStringBuilder.MinPoolSize = Math.Min(limits.MinConnectionPoolSize, connectionStringBuilder.MaxPoolSize);
        connectionStringBuilder.ConnectionIdleLifetime = limits.ConnectionIdleLifetimeSeconds;
        connectionStringBuilder.ConnectionPruningInterval = limits.ConnectionPruningIntervalSeconds;
        // Always assigned, like the idle lifetime: an explicit 0 (unlimited) must reach Npgsql,
        // whose own default is 3600.
        connectionStringBuilder.ConnectionLifetime = limits.ConnectionLifetimeSeconds;

        connectionStringBuilder.CommandTimeout = limits.CommandTimeoutSeconds;
        connectionStringBuilder.WriteBufferSize = limits.BufferSizeBytes;
        connectionStringBuilder.ReadBufferSize = limits.BufferSizeBytes;
        // Schema headers always force multiplexing off (SET search_path is
        // per-physical-connection and unsafe with multiplexing).
        var useMultiplexing = ResolveMultiplexing(limits.Multiplexing, schemaHeadersEnabled);
        connectionStringBuilder.Multiplexing = useMultiplexing;
        // Keep NoResetOnClose=true when schema headers are off so that RESET ALL
        // is NOT sent on pool return — otherwise Npgsql clears the session settings
        // (timeouts + search_path) applied by the physical-connection initializer
        // below, breaking schema-qualified queries on reused connections.  When
        // schema headers are enabled (test isolation), we need the reset so
        // per-test SET search_path overrides are cleared.
        connectionStringBuilder.NoResetOnClose = !schemaHeadersEnabled;

        if (useMultiplexing)
        {
            // Npgsql multiplexing does not support keepalive settings.
            connectionStringBuilder.KeepAlive = 0;
            connectionStringBuilder.TcpKeepAliveTime = 0;
            connectionStringBuilder.TcpKeepAliveInterval = 0;
        }
        else
        {
            connectionStringBuilder.KeepAlive = 30;
            connectionStringBuilder.TcpKeepAliveTime = 30;
            connectionStringBuilder.TcpKeepAliveInterval = 2;
        }

        // SECURITY: server-side timeouts (lock/statement/idle-in-transaction) prevent
        // indefinite blocking, and an optional default search_path avoids a
        // per-request SET round-trip. How these session settings reach the server
        // matters:
        //
        // - Default path (no multiplexing, no schema headers): apply them via a
        //   physical-connection initializer that runs plain SET statements right
        //   after each physical connection opens. Combined with NoResetOnClose=true
        //   (no RESET ALL on pool return, see above) the settings last for the
        //   lifetime of the physical connection — identical semantics to the
        //   previous startup-options approach. Crucially this avoids the libpq
        //   `options` STARTUP parameter, which AWS RDS Proxy rejects outright
        //   ("0A000: Feature not supported: RDS Proxy currently doesn't support
        //   command-line options") and which transaction-mode poolers (pgbouncer)
        //   break on. Behind RDS Proxy the per-connection SET causes session
        //   pinning — acceptable: connection-slot protection is the reason a proxy
        //   is deployed in the first place.
        //
        // - Multiplexing: keep the `options` startup parameter. Startup parameters
        //   become per-session defaults that survive RESET ALL, which is the only
        //   reliable way to guarantee these settings when commands from many logical
        //   sessions interleave over shared physical connections. Consequence:
        //   Limits:Connections:Multiplexing=true is mutually exclusive with
        //   RDS Proxy / transaction-mode poolers (documented in
        //   docs/reference/configuration/data-sources/postgis.md). Multiplexing
        //   already defaults off (see ResolveMultiplexing).
        //
        // - Schema headers (test isolation): keep the `options` startup parameter.
        //   NoResetOnClose=false in this mode, so Npgsql resets session state on
        //   every pool return; initializer-applied SETs would be wiped by the first
        //   reset, while startup options survive RESET ALL as session defaults. This
        //   mode is test-only and never runs behind a connection proxy.
        //
        // - Database:SessionSettings:Mode=role-defaults: emit nothing. The settings
        //   come from the database role's defaults (ALTER ROLE ... SET ...), which
        //   PostgreSQL applies at session start and which survive RESET ALL. No
        //   session SET means RDS Proxy can multiplex instead of pinning each client
        //   connection. The role defaults are verified once at
        //   startup by PostgresSessionSettingsVerificationService, which warns with
        //   the ALTER ROLE statements to run; the server never runs ALTER ROLE.
        if (sessionSettingsMode == DatabaseSessionSettingsMode.RoleDefaults)
        {
            return;
        }

        var searchPathSchema = ResolveSearchPathSchema(schemaHeadersEnabled, defaultSchema);

        if (useMultiplexing || schemaHeadersEnabled)
        {
            connectionStringBuilder.Options = BuildSessionSettingsStartupOptions(limits, searchPathSchema);
        }
        else
        {
            if (releaseSessionOnClose)
            {
                connectionStringBuilder.Pooling = false;
                connectionStringBuilder.MinPoolSize = 0;
            }
            else if (connectionStringBuilder.MaxAutoPrepare == 0)
            {
                // Enable Npgsql's native per-physical-connection auto-prepare LRU on pooled
                // long-lived connections (never with multiplexing, schema-header resets,
                // unpooled Lambda sessions, or role-defaults proxy mode).
                connectionStringBuilder.MaxAutoPrepare = DefaultMaxAutoPrepare;
                connectionStringBuilder.AutoPrepareMinUsages = DefaultAutoPrepareMinUsages;
            }

            var initializerSql = BuildSessionSettingsSql(limits, searchPathSchema);
            builder.UsePhysicalConnectionInitializer(
                connection =>
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = initializerSql;
                    command.ExecuteNonQuery();
                },
                async connection =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = initializerSql;
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                });
        }
    }

    internal static string? ResolveSearchPathSchema(bool schemaHeadersEnabled, string? defaultSchema)
    {
        if (!schemaHeadersEnabled &&
            !string.IsNullOrWhiteSpace(defaultSchema) &&
            SchemaSearchPath.IsValidIdentifier(defaultSchema))
        {
            return defaultSchema.Trim();
        }

        return null;
    }

    internal static string BuildSessionSettingsStartupOptions(ConnectionLimits limits, string? searchPathSchema)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var (lockTimeout, statementTimeout, idleTimeout) = GetTimeoutSeconds(limits);
        var options =
            $"-c lock_timeout={lockTimeout}s -c statement_timeout={statementTimeout}s -c idle_in_transaction_session_timeout={idleTimeout}s";

        if (searchPathSchema is not null)
        {
            options += $" -c search_path=\"{searchPathSchema}\",public";
        }

        return options;
    }

    // Session settings are applied with SET after connect, because the options startup parameter is incompatible with RDS Proxy and pgbouncer.
    internal static string BuildSessionSettingsSql(ConnectionLimits limits, string? searchPathSchema)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var (lockTimeout, statementTimeout, idleTimeout) = GetTimeoutSeconds(limits);
        // codeql[cs/sql-injection]: timeout values are integers derived from configuration
        // TimeSpans, and searchPathSchema is validated against the ^[A-Za-z_][A-Za-z0-9_]*$
        // allow-list in ResolveSearchPathSchema; PostgreSQL SET does not accept parameter
        // binding for these settings.
        var sql =
            $"SET lock_timeout = '{lockTimeout}s'; " +
            $"SET statement_timeout = '{statementTimeout}s'; " +
            $"SET idle_in_transaction_session_timeout = '{idleTimeout}s';";

        if (searchPathSchema is not null)
        {
            sql += $" SET search_path = \"{searchPathSchema}\", public;";
        }

        return sql;
    }

    private static (int LockTimeout, int StatementTimeout, int IdleTimeout) GetTimeoutSeconds(ConnectionLimits limits)
        => ((int)limits.LockTimeout.TotalSeconds,
            (int)limits.StatementTimeout.TotalSeconds,
            (int)limits.IdleInTransactionTimeout.TotalSeconds);

    // An unrecognized multiplexing value falls back to off, so a typo cannot turn multiplexing on.
    internal static bool ResolveMultiplexing(string? multiplexingSetting, bool schemaHeadersEnabled)
    {
        if (schemaHeadersEnabled)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(multiplexingSetting))
        {
            return false;
        }

        if (string.Equals(multiplexingSetting, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(multiplexingSetting, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Includes "false" and any unrecognized token — default to the safe off
        // behavior so typos cannot silently flip the runtime contract.
        return false;
    }

    private static int ReadInt(IConfiguration section, string key, int fallback)
        => int.TryParse(section[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static bool ReadBool(IConfiguration section, string key, bool fallback)
        => bool.TryParse(section[key], out var value) ? value : fallback;

    private static TimeSpan ReadTimeSpan(IConfiguration section, string key, TimeSpan fallback)
    {
        var configured = section[key];
        if (string.IsNullOrWhiteSpace(configured))
        {
            return fallback;
        }

        return TimeSpan.TryParse(configured, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException(
                $"Limits:Connections:{key} value '{configured}' is not a time span. Write it as hh:mm:ss, for example 00:00:30.");
    }

    private static void ThrowIfSessionTimeoutsInvalid(ConnectionLimits limits)
    {
        var failures = LimitsOptionsValidator.SessionTimeoutFailures(limits);
        if (failures.Count > 0)
        {
            throw new InvalidOperationException("Invalid limits configuration: " + string.Join(" ", failures));
        }
    }
}
