// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp.Engine;
using Honua.Core.Features.Infrastructure.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

internal static partial class PostgresMigrationDeadlockRetry
{
    private const int MaximumAttempts = 3;
    private static readonly TimeSpan _baseRetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromSeconds(1);

    internal static async Task<DatabaseUpgradeResult> RunAsync(
        Func<UpgradeEngine> createUpgrader,
        CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        var log = logger ?? NullLogger.Instance;
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = createUpgrader().PerformUpgrade();
            if (result.Successful || attempt == MaximumAttempts || !IsTransientContention(result.Error))
            {
                return result;
            }

            // DbUp has rolled back the scripts and journal. Rebuild its cached journal state too.
            var delay = StartupDatabaseResilience.GetRetryDelay(attempt, _baseRetryDelay, _maxRetryDelay, Random.Shared);
            MigrationContentionRetry(
                log,
                attempt,
                MaximumAttempts,
                delay.TotalMilliseconds,
                FindSqlState(result.Error) ?? "unknown",
                result.Error);
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string? FindSqlState(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres.SqlState;
            }
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Database migration attempt {Attempt}/{MaxAttempts} hit transient lock contention (SQLSTATE {SqlState}); retrying in {DelayMs:F0} ms.")]
    private static partial void MigrationContentionRetry(
        ILogger logger, int attempt, int maxAttempts, double delayMs, string sqlState, Exception? exception);

    internal static bool IsTransientContention(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.DeadlockDetected
                        or PostgresErrorCodes.LockNotAvailable
                        or PostgresErrorCodes.SerializationFailure,
                })
            {
                return true;
            }
        }

        return false;
    }
}
