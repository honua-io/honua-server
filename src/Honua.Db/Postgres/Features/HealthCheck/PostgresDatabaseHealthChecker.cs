// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.HealthCheck.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.HealthCheck;

internal sealed partial class PostgresDatabaseHealthChecker(
    IAdoNetDatabaseConnectionProvider connectionProvider,
    ILogger<PostgresDatabaseHealthChecker> logger)
    : IDatabaseHealthChecker
{
    private const int HealthProbeTimeoutSeconds = 5;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider =
        connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));

    private readonly ILogger<PostgresDatabaseHealthChecker> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<bool> IsDatabaseHealthyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(HealthProbeTimeoutSeconds));
            var probeToken = probeCts.Token;

            await using var probe = _connectionProvider is IDirectHealthProbeConnectionProvider directProvider
                ? await directProvider.OpenHealthProbeConnectionAsync(probeToken).ConfigureAwait(false)
                : new DirectHealthProbeLease(
                    await _connectionProvider.OpenConnectionAsync(probeToken).ConfigureAwait(false),
                    OnProbeSucceeded: null);

            await using var command = probe.Connection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.CommandTimeout = HealthProbeTimeoutSeconds;
            _ = await command.ExecuteScalarAsync(probeToken).ConfigureAwait(false);

            probe.OnProbeSucceeded?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: a health check must never throw regardless of the underlying
        // failure — any exception means "unhealthy", so log for diagnostics and return false.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.HealthCheckFailed(_logger, ex);
            return false;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 2100,
            Level = LogLevel.Warning,
            Message = "PostgreSQL database health check failed")]
        public static partial void HealthCheckFailed(ILogger logger, Exception exception);
    }
}
