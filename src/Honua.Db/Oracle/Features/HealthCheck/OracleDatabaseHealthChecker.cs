// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.HealthCheck.Abstractions;
using Honua.Db.Oracle.Features.FeatureStore.Services;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Oracle.Features.HealthCheck;

internal sealed partial class OracleDatabaseHealthChecker(
    IOracleConnectionFactory connectionFactory,
    ILogger<OracleDatabaseHealthChecker> logger)
    : IDatabaseHealthChecker
{
    private const int ProbeCommandTimeoutSeconds = 5;

    private readonly IOracleConnectionFactory _connectionFactory =
        connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));

    private readonly ILogger<OracleDatabaseHealthChecker> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<bool> IsDatabaseHealthyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await _connectionFactory
                .OpenAsync(dataConnection: null, cancellationToken)
                .ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM DUAL";
            command.CommandTimeout = ProbeCommandTimeoutSeconds;
            _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: a health check must report unhealthy rather than throw
        // for any connection, timeout, or driver failure; the failure is logged for diagnosis.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.HealthCheckFailed(_logger, ex);
            return false;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 7105,
            Level = LogLevel.Warning,
            Message = "Oracle database health check failed")]
        public static partial void HealthCheckFailed(ILogger logger, Exception exception);
    }
}
