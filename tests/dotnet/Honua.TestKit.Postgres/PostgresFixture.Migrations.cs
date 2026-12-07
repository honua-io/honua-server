// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.TestKit;

public sealed partial class PostgresFixture
{
    internal static async Task<DbUp.Engine.DatabaseUpgradeResult> ExecuteUpgradeWithDeadlockRetryAsync(
        Func<Func<Task>, CancellationToken, Task> runUnderLock,
        Func<DbUp.Engine.DatabaseUpgradeResult> performUpgrade,
        CancellationToken cancellationToken)
    {
        DbUp.Engine.DatabaseUpgradeResult? result = null;
        try
        {
            await runUnderLock(
                () =>
                {
                    // DbUp catches PostgresException inside PerformUpgrade() and returns it in
                    // DatabaseUpgradeResult.Error instead of throwing, so rethrow transient lock
                    // failures (40P01/40001) to engage RunUnderSchemaMutationLockAsync's retry loop.
                    result = performUpgrade();
                    if (!result.Successful && FindTransientLockFailure(result.Error) is { } lockFailure)
                    {
                        throw lockFailure;
                    }

                    return Task.CompletedTask;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (result is { Successful: false } && IsTransientLockFailure(ex))
        {
            // All retry attempts were exhausted; return the final failed DbUp result rather
            // than changing the method's non-throwing contract.
        }

        return result!;
    }

    internal static PostgresException? FindTransientLockFailure(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres && IsTransientLockFailure(postgres))
            {
                return postgres;
            }
        }

        return null;
    }
}
