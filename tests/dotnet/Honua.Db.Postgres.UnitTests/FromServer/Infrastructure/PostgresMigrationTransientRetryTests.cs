// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure;

[Protocol(TestProtocols.TestQuality)]
public sealed class PostgresMigrationTransientRetryTests
{
    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData("53300")]
    [InlineData("57P03")]
    [InlineData("08006")]
    [InlineData("55P03")]
    [InlineData("40P01")]
    [InlineData("40001")]
    public async Task ExecuteAsync_TransientThrownPostgresErrors_RetriesWithBoundedJitteredBackoffAndSucceeds(string sqlState)
    {
        var recordedDelays = new List<TimeSpan>();
        var policy = new MigrationRetryPolicy(4, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500))
        {
            Jitter = new Random(42),
            DelayAsync = (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            },
        };

        var attempts = 0;
        var result = await PostgresMigrationTransientRetry.ExecuteAsync(
            _ =>
            {
                if (++attempts < 3)
                {
                    throw BuildPostgresException(sqlState);
                }

                return Task.FromResult(DatabaseMigrationResult.Succeeded(["001_init.sql"]));
            },
            policy,
            CancellationToken.None);

        result.Successful.Should().BeTrue();
        attempts.Should().Be(3);
        recordedDelays.Should().HaveCount(2);
        recordedDelays[0].Should().BeGreaterThanOrEqualTo(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(100));
        recordedDelays[1].Should().BeGreaterThanOrEqualTo(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(200));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_TransientSocketAndTimeoutErrors_RetriesAndSucceeds()
    {
        var recordedDelays = new List<TimeSpan>();
        var policy = new MigrationRetryPolicy(4, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200))
        {
            Jitter = new Random(7),
            DelayAsync = (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            },
        };

        var attempts = 0;
        var result = await PostgresMigrationTransientRetry.ExecuteAsync(
            _ =>
            {
                attempts++;
                return attempts switch
                {
                    1 => throw new SocketException((int)SocketError.ConnectionRefused),
                    2 => throw new TimeoutException("connect timeout"),
                    _ => Task.FromResult(DatabaseMigrationResult.Succeeded([])),
                };
            },
            policy,
            CancellationToken.None);

        result.Successful.Should().BeTrue();
        attempts.Should().Be(3);
        recordedDelays.Should().HaveCount(2);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_TransientConnectivityResultFailure_RetriesAndSucceeds()
    {
        var recordedDelays = new List<TimeSpan>();
        var policy = new MigrationRetryPolicy(3, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200))
        {
            Jitter = new Random(11),
            DelayAsync = (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            },
        };

        var attempts = 0;
        var result = await PostgresMigrationTransientRetry.ExecuteAsync(
            _ =>
            {
                if (++attempts == 1)
                {
                    return Task.FromResult(DatabaseMigrationResult.Failed(BuildPostgresException("08006"), "transient"));
                }

                return Task.FromResult(DatabaseMigrationResult.Succeeded(["001_init.sql"]));
            },
            policy,
            CancellationToken.None);

        result.Successful.Should().BeTrue();
        attempts.Should().Be(2);
        recordedDelays.Should().ContainSingle();
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData("42601")]
    [InlineData("28P01")]
    [InlineData("23514")]
    public async Task ExecuteAsync_PermanentPostgresError_DoesNotRetry(string sqlState)
    {
        var policy = new MigrationRetryPolicy(4, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50))
        {
            DelayAsync = (_, _) => Task.CompletedTask,
        };

        var attempts = 0;
        Func<Task> act = () => PostgresMigrationTransientRetry.ExecuteAsync(
            _ =>
            {
                attempts++;
                throw BuildPostgresException(sqlState);
            },
            policy,
            CancellationToken.None);

        await act.Should().ThrowAsync<PostgresException>();
        attempts.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_AdvisoryLockTimeout_DoesNotRetryFullWaitWindow()
    {
        var policy = new MigrationRetryPolicy(4, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50))
        {
            DelayAsync = (_, _) => Task.CompletedTask,
        };

        var attempts = 0;
        var result = await PostgresMigrationTransientRetry.ExecuteAsync(
            _ =>
            {
                attempts++;
                var error = new MigrationAdvisoryLockTimeoutException(
                    PostgresMigrationAdvisoryLock.FormatTimeoutMessage(TimeSpan.FromMinutes(5)));
                return Task.FromResult(DatabaseMigrationResult.Failed(error, error.Message));
            },
            policy,
            CancellationToken.None);

        result.Successful.Should().BeFalse();
        result.Error.Should().BeOfType<MigrationAdvisoryLockTimeoutException>();
        result.ErrorMessage.Should().Be("Timed out waiting 5 minute(s) for database migration lock.");
        attempts.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_ExhaustedTransientFailures_StopsAtMaxAttempts()
    {
        var recordedDelays = new List<TimeSpan>();
        var policy = new MigrationRetryPolicy(3, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80))
        {
            Jitter = new Random(19),
            DelayAsync = (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            },
        };

        var attempts = 0;
        Func<Task> act = () => PostgresMigrationTransientRetry.ExecuteAsync(
            _ =>
            {
                attempts++;
                throw BuildPostgresException("53300");
            },
            policy,
            CancellationToken.None);

        await act.Should().ThrowAsync<PostgresException>();
        attempts.Should().Be(3);
        recordedDelays.Should().HaveCount(2);
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData("55P03")]
    [InlineData("40P01")]
    [InlineData("40001")]
    [InlineData("53300")]
    [InlineData("57P03")]
    [InlineData("08006")]
    public void IsTransientMigrationError_TransientSqlStates_ReturnsTrue(string sqlState)
    {
        var exception = BuildPostgresException(sqlState);

        StartupDatabaseResilience.IsTransientMigrationError(exception).Should().BeTrue();
        StartupDatabaseResilience.IsTransientMigrationError(new NpgsqlException("wrapped", exception)).Should().BeTrue();
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData("42601")]
    [InlineData("28P01")]
    [InlineData("23514")]
    public void IsTransientMigrationError_PermanentSqlStates_ReturnsFalse(string sqlState)
    {
        var exception = BuildPostgresException(sqlState);

        StartupDatabaseResilience.IsTransientMigrationError(exception).Should().BeFalse();
        StartupDatabaseResilience.IsTransientMigrationError(new NpgsqlException("wrapped", exception)).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void IsTransientMigrationError_AdvisoryLockTimeoutWithQueryCanceledInner_RemainsTransientForDegradedRecovery()
    {
        var queryCanceled = BuildPostgresException(PostgresErrorCodes.QueryCanceled);
        var lockTimeout = new MigrationAdvisoryLockTimeoutException(
            PostgresMigrationAdvisoryLock.FormatTimeoutMessage(TimeSpan.FromMinutes(5)),
            queryCanceled);

        StartupDatabaseResilience.IsTransientConnectivityError(lockTimeout).Should().BeTrue();
        StartupDatabaseResilience.IsTransientMigrationError(lockTimeout).Should().BeTrue();
        PostgresMigrationTransientRetry.IsRetryableResultFailure(lockTimeout).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void DescribeFailureClass_LockTimeoutSqlState_SanitizesProviderMessage()
    {
        var exception = new PostgresException("canceling statement due to lock timeout on host.internal", "ERROR", "ERROR", "55P03");

        var described = StartupDatabaseResilience.DescribeFailureClass(exception);

        described.Should().Be("SQLSTATE 55P03 (class 55: object not in prerequisite state)");
        described.Should().NotContain("host.internal");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_TransientRetry_LogsWarningWithAttemptAndErrorType()
    {
        var logger = NSubstitute.Substitute.For<Microsoft.Extensions.Logging.ILogger>();
        logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Warning).Returns(true);
        var policy = new MigrationRetryPolicy(3, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50))
        {
            Jitter = new Random(1),
            DelayAsync = (_, _) => Task.CompletedTask,
            Logger = logger,
        };
        var attempts = 0;

        var result = await PostgresMigrationTransientRetry.ExecuteAsync(
            _ => ++attempts == 1
                ? throw BuildPostgresException(PostgresErrorCodes.ConnectionFailure)
                : Task.FromResult(DatabaseMigrationResult.Succeeded(["001_init.sql"])),
            policy,
            CancellationToken.None);

        result.Successful.Should().BeTrue();
        logger.ReceivedCalls().Should().ContainSingle(call =>
            call.GetMethodInfo().Name == nameof(Microsoft.Extensions.Logging.ILogger.Log)
            && Equals(call.GetArguments()[0], Microsoft.Extensions.Logging.LogLevel.Warning)
            && (call.GetArguments()[2]!.ToString() ?? string.Empty).Contains("attempt 1/3", StringComparison.Ordinal)
            && (call.GetArguments()[2]!.ToString() ?? string.Empty).Contains("PostgresException", StringComparison.Ordinal));
    }

    private static PostgresException BuildPostgresException(string sqlState)
        => new(messageText: "test", severity: "ERROR", invariantSeverity: "ERROR", sqlState: sqlState);
}
