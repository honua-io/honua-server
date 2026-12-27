// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;
using ConnectionHealthStatus = Honua.Core.Features.Security.Domain.ConnectionHealthStatus;

namespace Honua.Db.MySql.Features.Security;

internal sealed partial class MySqlConnectionDriver : IConnectionDriver, ISecureConnectionStringPolicy
{
    private readonly ILogger<MySqlConnectionDriver> _logger;

    public MySqlConnectionDriver(ILogger<MySqlConnectionDriver> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Provider => DataProviderNames.MySql;

    public ConnectionStringSecurity InspectConnectionString(string connectionString)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString);
        ConnectionStringKeywordPolicy.EnsureAllowed(builder,
            "Server", "Port", "Database", "User ID", "Password", "SSL Mode",
            "Connection Timeout", "Default Command Timeout", "Cancellation Timeout",
            "Pooling", "Minimum Pool Size", "Maximum Pool Size", "Connection Lifetime",
            "Connection Idle Timeout", "Connection Reset", "Keepalive", "Load Balance",
            "Application Name", "Auto Enlist", "Use Affected Rows", "Allow User Variables");
        if (builder.Port is < 1 or > 65535)
        {
            throw new ArgumentException("MySQL port must be between 1 and 65535.");
        }

        var effectiveSslMode = MapCoreSslMode(builder.SslMode);
        return new(ConnectionStringKeywordPolicy.SplitHosts(builder.Server), effectiveSslMode >= CoreSslMode.Require)
        {
            Port = (int)builder.Port,
            EffectiveSslMode = effectiveSslMode,
        };
    }

    public bool MatchesDeclaredHost(string declaredHost, string resolvedHost)
    {
        var target = resolvedHost.Trim().Trim('[', ']');
        return declaredHost.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(host => string.Equals(host.Trim('[', ']'), target, StringComparison.OrdinalIgnoreCase));
    }

    public string BuildConnectionString(ConnectionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(target), target.Port, "MySQL port must be between 1 and 65535.");
        }

        return new MySqlConnectionStringBuilder
        {
            Server = target.Host,
            Port = (uint)target.Port,
            Database = target.Database,
            UserID = target.Username,
            Password = target.Password,
            SslMode = MapSslMode(target.SslMode),
            ConnectionTimeout = 5
        }.ConnectionString;
    }

    public async Task<ConnectionHealthStatus> TestConnectionAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.CommandTimeout = 5;
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

            return ConnectionProbe.Evaluate(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentionally generic: this is a connection-test probe (admin "test this
        // connection" flow) that must report Unhealthy rather than throw for any
        // driver/network/auth failure; the exception is logged via LogProbeFailed.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProbeFailed(ex);
            return ConnectionHealthStatus.Unhealthy;
        }
    }

    [LoggerMessage(EventId = 7102, Level = LogLevel.Warning, Message = "MySQL connection probe failed")]
    private partial void LogProbeFailed(Exception exception);

    private static MySqlSslMode MapSslMode(CoreSslMode sslMode) => sslMode switch
    {
        CoreSslMode.Disable => MySqlSslMode.None,
        CoreSslMode.Allow => MySqlSslMode.Preferred,
        CoreSslMode.Prefer => MySqlSslMode.Preferred,
        CoreSslMode.Require => MySqlSslMode.Required,
        CoreSslMode.VerifyCa => MySqlSslMode.VerifyCA,
        CoreSslMode.VerifyFull => MySqlSslMode.VerifyFull,
        _ => MySqlSslMode.Preferred
    };

    private static CoreSslMode MapCoreSslMode(MySqlSslMode sslMode) => sslMode switch
    {
        MySqlSslMode.None => CoreSslMode.Disable,
        MySqlSslMode.Preferred => CoreSslMode.Prefer,
        MySqlSslMode.Required => CoreSslMode.Require,
        MySqlSslMode.VerifyCA => CoreSslMode.VerifyCa,
        MySqlSslMode.VerifyFull => CoreSslMode.VerifyFull,
        _ => throw new ArgumentException($"Unsupported MySQL SSL mode '{sslMode}'.")
    };
}

public static class MySqlConnectionDriverServiceCollectionExtensions
{
    public static IServiceCollection AddMySqlConnectionDriver(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionDriver, MySqlConnectionDriver>());
        return services;
    }
}
