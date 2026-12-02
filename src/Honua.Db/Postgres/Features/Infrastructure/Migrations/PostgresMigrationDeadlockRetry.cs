// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp.Engine;
using Honua.Core.Features.Infrastructure.Resilience;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

internal static class PostgresMigrationDeadlockRetry
{
    private const int MaximumAttempts = 3;
    private static readonly TimeSpan _baseRetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromSeconds(1);

    internal static async Task<DatabaseUpgradeResult> RunAsync(Func<UpgradeEngine> createUpgrader, CancellationToken cancellationToken)
    {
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
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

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
