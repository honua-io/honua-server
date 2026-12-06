// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using ConnectionFailureReason = Honua.Core.Features.Security.Domain.ConnectionFailureReason;
using ConnectionHealthStatus = Honua.Core.Features.Security.Domain.ConnectionHealthStatus;
using ConnectionTestOutcome = Honua.Core.Features.Security.Domain.ConnectionTestOutcome;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.Postgres.Features.Security;

internal sealed partial class PostgresConnectionDriver : IConnectionDiagnosingDriver
{
    private readonly ILogger<PostgresConnectionDriver> _logger;

    public PostgresConnectionDriver(ILogger<PostgresConnectionDriver> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Provider => DataProviderNames.Postgis;

    public string BuildConnectionString(ConnectionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        return new NpgsqlConnectionStringBuilder
        {
            Host = target.Host,
            Port = target.Port,
            Database = target.Database,
            Username = target.Username,
            Password = target.Password,
            SslMode = MapSslMode(target.SslMode)
        }.ConnectionString;
    }

    public async Task<ConnectionHealthStatus> TestConnectionAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
        => (await DiagnoseConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false)).IsHealthy
            ? ConnectionHealthStatus.Healthy
            : ConnectionHealthStatus.Unhealthy;

    // Opens the connection and checks that PostGIS is installed, because table discovery and publishing need it.
    public async Task<ConnectionTestOutcome> DiagnoseConnectionAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            return await PostGisPresence.IsInstalledAsync(connection, cancellationToken).ConfigureAwait(false)
                ? ConnectionTestOutcome.Healthy
                : ConnectionTestOutcome.Failed(ConnectionFailureReason.PostGisMissing);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A connection test reports why it failed rather than throwing; the detail stays in the log.
            LogProbeFailed(ex);
            return ConnectionTestOutcome.Failed(PostgresConnectionFailureClassifier.Classify(ex));
        }
    }

    [LoggerMessage(EventId = 7101, Level = LogLevel.Warning, Message = "PostgreSQL connection probe failed")]
    private partial void LogProbeFailed(Exception exception);

    internal static Npgsql.SslMode MapSslMode(CoreSslMode sslMode) => sslMode switch
    {
        CoreSslMode.Disable => Npgsql.SslMode.Disable,
        CoreSslMode.Allow => Npgsql.SslMode.Allow,
        CoreSslMode.Prefer => Npgsql.SslMode.Prefer,
        CoreSslMode.Require => Npgsql.SslMode.Require,
        CoreSslMode.VerifyCa => Npgsql.SslMode.VerifyCA,
        CoreSslMode.VerifyFull => Npgsql.SslMode.VerifyFull,
        _ => Npgsql.SslMode.Prefer
    };
}

public static class PostgresConnectionDriverServiceCollectionExtensions
{
    public static IServiceCollection AddPostgresConnectionDriver(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionDriver, PostgresConnectionDriver>());
        return services;
    }
}
