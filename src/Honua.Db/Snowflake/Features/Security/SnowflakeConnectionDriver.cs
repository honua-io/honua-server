// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Snowflake.Data.Client;
using ConnectionHealthStatus = Honua.Core.Features.Security.Domain.ConnectionHealthStatus;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.Snowflake.Features.Security;

internal sealed partial class SnowflakeConnectionDriver : IConnectionDriver, ISecureConnectionStringPolicy
{
    private readonly ILogger<SnowflakeConnectionDriver> _logger;

    public SnowflakeConnectionDriver(ILogger<SnowflakeConnectionDriver> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Provider => DataProviderNames.Snowflake;

    public ConnectionStringSecurity InspectConnectionString(string connectionString)
    {
        // Snowflake.Data itself uses DbConnectionStringBuilder rather than exposing a
        // typed builder. Keep its explicit endpoint/credential form equally bounded.
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        ConnectionStringKeywordPolicy.EnsureAllowed(builder,
            "account", "host", "port", "scheme", "user", "password", "db", "schema", "warehouse", "role",
            "authenticator", "token", "connection_timeout", "pooling", "poolingEnabled", "minPoolSize", "maxPoolSize");
        if (builder.TryGetValue("scheme", out var scheme) &&
            !string.Equals(scheme.ToString(), "https", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Snowflake connections must use HTTPS.");
        }
        if (builder.TryGetValue("authenticator", out var authenticator) &&
            !string.Equals(authenticator.ToString(), "snowflake", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(authenticator.ToString(), "oauth", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Snowflake authenticator must not invoke an external endpoint or local credential file.");
        }
        var host = ResolveDestinationHost(builder);
        var port = ParsePort(builder);
        return new(ConnectionStringKeywordPolicy.SplitHosts(host), true)
        {
            Port = port,
            EffectiveSslMode = CoreSslMode.VerifyFull,
        };
    }

    private static string ResolveDestinationHost(DbConnectionStringBuilder builder)
    {
        if (builder.TryGetValue("host", out var configuredHost))
        {
            return configuredHost.ToString() ?? string.Empty;
        }
        if (builder.TryGetValue("account", out var account) && IsValidAccountIdentifier(account.ToString()))
        {
            // Snowflake.Data 6.1 defaults allowUnderscoresInHost=false and folds
            // account underscores to hyphens before composing its destination.
            // https://github.com/snowflakedb/snowflake-connector-net/blob/v6.1.0/Snowflake.Data/Core/Session/SFSessionProperty.cs
            return account.ToString()!.Replace('_', '-') + ".snowflakecomputing.com";
        }
        throw new ArgumentException("Snowflake connection must name an explicit account or host.");
    }

    private static int ParsePort(DbConnectionStringBuilder builder)
    {
        if (!builder.TryGetValue("port", out var configuredPort) ||
            string.IsNullOrWhiteSpace(configuredPort?.ToString()))
        {
            return 443;
        }
        if (!int.TryParse(configuredPort.ToString()!.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            throw new ArgumentException("Snowflake connection port must be an integer between 1 and 65535.");
        }
        return port;
    }

    public bool MatchesDeclaredHost(string declaredHost, string resolvedHost)
    {
        var normalizedDeclared = declaredHost.Trim().Trim('[', ']');
        var normalizedResolved = resolvedHost.Trim().Trim('[', ']');
        if (string.Equals(normalizedDeclared, normalizedResolved, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!normalizedDeclared.EndsWith(".snowflakecomputing.com", StringComparison.OrdinalIgnoreCase)
            && IsValidAccountIdentifier(normalizedDeclared))
        {
            var accountHost = normalizedDeclared.Replace('_', '-') + ".snowflakecomputing.com";
            return string.Equals(accountHost, normalizedResolved, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsValidAccountIdentifier(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    public string BuildConnectionString(ConnectionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        // Snowflake addresses an account identifier rather than a host:port; the console surfaces the
        // "host" field as "Account" for this provider, and the "database" field as the default database.
        // Snowflake.Data parses the string with DbConnectionStringBuilder, so build it with the same type:
        // values containing ';', '=' or quotes are quoted and cannot add keys of their own.
        var builder = new DbConnectionStringBuilder
        {
            ["account"] = target.Host ?? string.Empty,
            ["user"] = target.Username ?? string.Empty,
            ["password"] = target.Password ?? string.Empty,
            ["db"] = target.Database ?? string.Empty
        };

        return builder.ConnectionString;
    }

    public async Task<ConnectionHealthStatus> TestConnectionAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new SnowflakeDbConnection { ConnectionString = connectionString };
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

    [LoggerMessage(EventId = 7204, Level = LogLevel.Warning, Message = "Snowflake connection probe failed")]
    private partial void LogProbeFailed(Exception exception);
}

public static class SnowflakeConnectionDriverServiceCollectionExtensions
{
    public static IServiceCollection AddSnowflakeConnectionDriver(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionDriver, SnowflakeConnectionDriver>());
        return services;
    }
}
