// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

internal sealed record MigrationRetryPolicy(int MaxAttempts, TimeSpan BaseDelay, TimeSpan MaxDelay)
{
    internal static readonly MigrationRetryPolicy Default = new(
        MaxAttempts: 4,
        BaseDelay: TimeSpan.FromMilliseconds(250),
        MaxDelay: TimeSpan.FromSeconds(2));

    internal Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; init; }

    internal Random? Jitter { get; init; }

    internal ILogger? Logger { get; init; }
}

internal static partial class PostgresMigrationTransientRetry
{
    internal static async Task<DatabaseMigrationResult> ExecuteAsync(
        Func<CancellationToken, Task<DatabaseMigrationResult>> attemptAsync,
        MigrationRetryPolicy policy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attemptAsync);
        ArgumentNullException.ThrowIfNull(policy);

        var maxAttempts = Math.Max(1, policy.MaxAttempts);
        var delayAsync = policy.DelayAsync ?? DefaultDelayAsync;
        var jitter = policy.Jitter ?? Random.Shared;
        var logger = policy.Logger ?? NullLogger.Instance;

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Exception? failure = null;
            try
            {
                var result = await attemptAsync(cancellationToken).ConfigureAwait(false);
                if (result.Successful || attempt >= maxAttempts || !IsRetryableResultFailure(result.Error))
                {
                    return result;
                }

                failure = result.Error;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsRetryableThrownException(ex))
            {
                // Bounded backoff below retries transient connectivity or lock-contention exceptions.
                failure = ex;
            }

            var delay = StartupDatabaseResilience.GetRetryDelay(attempt, policy.BaseDelay, policy.MaxDelay, jitter);
            MigrationAttemptRetry(
                logger,
                attempt,
                maxAttempts,
                delay.TotalMilliseconds,
                failure?.GetType().Name ?? "unknown",
                failure);
            await delayAsync(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Database migration attempt {Attempt}/{MaxAttempts} failed transiently ({ErrorType}); retrying in {DelayMs:F0} ms.")]
    private static partial void MigrationAttemptRetry(
        ILogger logger, int attempt, int maxAttempts, double delayMs, string errorType, Exception? exception);

    internal static bool IsRetryableThrownException(Exception? error)
    {
        if (error is null or OperationCanceledException or MigrationAdvisoryLockTimeoutException)
        {
            return false;
        }

        if (error is AggregateException aggregate && aggregate.InnerExceptions.Count > 0)
        {
            return aggregate.InnerExceptions.All(IsRetryableThrownException);
        }

        return HasTransientMigrationConnectivityOrLockFailure(error);
    }

    internal static bool IsRetryableResultFailure(Exception? error)
    {
        if (error is null or OperationCanceledException or MigrationAdvisoryLockTimeoutException)
        {
            return false;
        }

        if (error is AggregateException aggregate && aggregate.InnerExceptions.Count > 0)
        {
            return aggregate.InnerExceptions.All(IsRetryableResultFailure);
        }

        // In-lock DDL contention (40P01/55P03/40001) already completed its inner retry budget
        // inside PostgresMigrationDeadlockRetry; outer result retries target dropped connections
        // and transient server availability failures.
        return HasTransientConnectivityFailure(error);
    }

    private static bool HasTransientMigrationConnectivityOrLockFailure(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is MigrationAdvisoryLockTimeoutException)
            {
                return false;
            }

            if (current is PostgresException postgres)
            {
                return StartupDatabaseResilience.IsTransientSqlState(postgres.SqlState)
                    || IsLockContentionSqlState(postgres.SqlState);
            }
        }

        return HasTransientClientFailure(error);
    }

    private static bool HasTransientConnectivityFailure(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is MigrationAdvisoryLockTimeoutException)
            {
                return false;
            }

            if (current is PostgresException postgres)
            {
                return StartupDatabaseResilience.IsTransientSqlState(postgres.SqlState);
            }
        }

        return HasTransientClientFailure(error);
    }

    private static bool HasTransientClientFailure(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is NpgsqlException npgsql)
            {
                return npgsql.IsTransient;
            }

            if (current is TimeoutException or SocketException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLockContentionSqlState(string? sqlState)
        => sqlState is PostgresErrorCodes.DeadlockDetected
            or PostgresErrorCodes.LockNotAvailable
            or PostgresErrorCodes.SerializationFailure;

    private static Task DefaultDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        => Task.Delay(delay, cancellationToken);
}
