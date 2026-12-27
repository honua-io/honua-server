// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;
using ConnectionHealthStatus = Honua.Core.Features.Security.Domain.ConnectionHealthStatus;

namespace Honua.Db.SqlServer.Features.Security;

internal sealed partial class SqlServerConnectionDriver : IConnectionDriver, ISecureConnectionStringPolicy
{
    private readonly ILogger<SqlServerConnectionDriver> _logger;

    public SqlServerConnectionDriver(ILogger<SqlServerConnectionDriver> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Provider => DataProviderNames.SqlServer;

    public ConnectionStringSecurity InspectConnectionString(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        ConnectionStringKeywordPolicy.EnsureAllowed(builder,
            "Data Source", "Initial Catalog", "User ID", "Password", "Encrypt", "Trust Server Certificate",
            "Connect Timeout", "Command Timeout", "Pooling", "Min Pool Size", "Max Pool Size",
            "Load Balance Timeout", "Connect Retry Count", "Connect Retry Interval", "Application Name",
            "Application Intent", "Multi Subnet Failover", "Multiple Active Result Sets", "Packet Size", "Enlist");
        if (builder.TrustServerCertificate)
        {
            throw new ArgumentException("Disabling server certificate validation is not permitted.");
        }
        var (hosts, port) = ParseDataSourceEndpoint(builder.DataSource);
        var requiresTls = builder.Encrypt != SqlConnectionEncryptOption.Optional;
        var effectiveSslMode = requiresTls ? CoreSslMode.VerifyFull : CoreSslMode.Disable;
        return new(hosts, requiresTls) { Port = port, EffectiveSslMode = effectiveSslMode };
    }

    private static (IReadOnlyList<string> Hosts, int? Port) ParseDataSourceEndpoint(string dataSource)
    {
        var source = dataSource.Trim();
        if (source.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            source = source[4..].Trim();
        }
        else if (source.Contains(':') && !source.StartsWith('['))
        {
            throw new ArgumentException("SQL Server connections must use a network host.");
        }
        if (source.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("LocalDB is not a permitted network destination.");
        }
        var parts = source.Split(',');
        if (parts.Length > 2)
        {
            throw new ArgumentException("SQL Server data source must specify at most one port.");
        }
        var hostAndInstance = parts[0].Trim();
        var port = ParseDataSourcePort(parts, hostAndInstance);
        var host = hostAndInstance.Split('\\')[0].Trim();
        if (Uri.CheckHostName(host.Trim('[', ']')) == UriHostNameType.Unknown)
        {
            throw new ArgumentException("SQL Server connections must name a network host.");
        }
        return (ConnectionStringKeywordPolicy.SplitHosts(host), port);
    }

    private static int? ParseDataSourcePort(string[] parts, string hostAndInstance)
    {
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort)
                || parsedPort is < 1 or > 65535)
            {
                throw new ArgumentException("SQL Server port must be an integer between 1 and 65535.");
            }
            return parsedPort;
        }
        return hostAndInstance.Contains('\\', StringComparison.Ordinal) ? null : 1433;
    }

    public bool MatchesDeclaredHost(string declaredHost, string resolvedHost)
    {
        var normalizedDeclared = declaredHost.Trim();
        if (normalizedDeclared.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            normalizedDeclared = normalizedDeclared[4..].Trim();
        }
        return string.Equals(
            normalizedDeclared.Trim('[', ']'),
            resolvedHost.Trim().Trim('[', ']'),
            StringComparison.OrdinalIgnoreCase);
    }

    public string BuildConnectionString(ConnectionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"{target.Host},{target.Port.ToString(CultureInfo.InvariantCulture)}",
            InitialCatalog = target.Database,
            UserID = target.Username,
            Password = target.Password,
            ConnectTimeout = 5
        };

        // SQL Server encrypts by default. "Disable" turns it off; encrypted modes require
        // a chain-valid certificate, including the Require mode.
        if (target.SslMode == CoreSslMode.Disable)
        {
            builder.Encrypt = false;
        }
        else
        {
            builder.Encrypt = true;
            builder.TrustServerCertificate = false;
        }

        return builder.ConnectionString;
    }

    public async Task<ConnectionHealthStatus> TestConnectionAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // `connectionString` is not guaranteed to have flowed through BuildConnectionString above:
            // the admin secure-connection test/probe paths can source it from an operator-supplied secret
            // reference instead (SecureConnectionEndpoints.HandleTestDraftConnection,
            // SecureConnectionResolver.ResolveConnectionStringInternalAsync), which bypasses this driver's
            // own Encrypt/TrustServerCertificate mapping entirely. Re-parse and force TLS so a secret-store
            // value that omits or disables encryption can never open a plaintext TDS session; per the MVP
            // deferrals, secure connections are "encrypted or secret references only" (never unencrypted).
            var encryptedConnectionString = SqlServerConnectionSecurity.RequireEncryption(connectionString);
            // codeql[cs/insecure-sql-connection]: RequireEncryption re-parses every incoming
            // connection string and overwrites Encrypt with true before SqlConnection sees it.
            // CodeQL traces the original test-endpoint value here but does not model that rewrite.
            await using var connection = new SqlConnection(encryptedConnectionString);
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
            LogProbeFailed();
            return ConnectionHealthStatus.Unhealthy;
        }
    }

    [LoggerMessage(EventId = 7103, Level = LogLevel.Warning, Message = "SQL Server connection probe failed")]
    private partial void LogProbeFailed();
}

public static class SqlServerConnectionDriverServiceCollectionExtensions
{
    public static IServiceCollection AddSqlServerConnectionDriver(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionDriver, SqlServerConnectionDriver>());
        return services;
    }
}
