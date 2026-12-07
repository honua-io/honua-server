// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using DbUp.Engine;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Infrastructure;

public class PostgresFixtureTests
{
    [Fact]
    public async Task ExecuteWithInitializationRetryAsync_WhenTransientFailuresRecover_RetriesUntilSuccess()
    {
        var attempts = 0;

        await PostgresFixture.ExecuteWithInitializationRetryAsync(
            () =>
            {
                attempts++;
                if (attempts < 3)
                {
                    throw new TimeoutException("container still starting");
                }

                return Task.CompletedTask;
            },
            maxAttempts: 3,
            baseDelay: TimeSpan.Zero);

        attempts.Should().Be(3);
    }

    [Fact]
    public async Task ExecuteWithInitializationRetryAsync_WhenTransientFailuresExhausted_ThrowsWrappedFailure()
    {
        var attempts = 0;

        var act = async () => await PostgresFixture.ExecuteWithInitializationRetryAsync(
            () =>
            {
                attempts++;
                throw new TimeoutException("container still starting");
            },
            maxAttempts: 3,
            baseDelay: TimeSpan.Zero);

        var exception = await act.Should().ThrowAsync<InvalidOperationException>();
        exception.Which.InnerException.Should().BeOfType<TimeoutException>();
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task ExecuteWithInitializationRetryAsync_WhenFailureIsNonTransient_DoesNotRetry()
    {
        var attempts = 0;

        var act = async () => await PostgresFixture.ExecuteWithInitializationRetryAsync(
            () =>
            {
                attempts++;
                throw new InvalidOperationException("invalid startup state");
            },
            maxAttempts: 5,
            baseDelay: TimeSpan.Zero);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("invalid startup state");
        attempts.Should().Be(1);
    }

    [UnitTest]
    public async Task WaitUntilAcceptingAsync_WhenPortListens_Returns()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        await PostgresEndpointProbe.WaitUntilAcceptingAsync("127.0.0.1", port, TimeSpan.FromSeconds(2));
    }

    [UnitTest]
    public async Task WaitUntilAcceptingAsync_WhenPortRefusesPastTheTimeout_Throws()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var act = () => PostgresEndpointProbe.WaitUntilAcceptingAsync("127.0.0.1", port, TimeSpan.FromMilliseconds(50));

        await act.Should().ThrowAsync<SocketException>();
    }

    [UnitTest]
    public async Task ExecuteUpgradeWithDeadlockRetryAsync_WhenDbUpCapturesDeadlock_RethrowsToEngageLockRetryAndSucceeds()
    {
        var attempts = 0;

        var result = await PostgresFixture.ExecuteUpgradeWithDeadlockRetryAsync(
            RunWithRetryAsync,
            () =>
            {
                attempts++;
                return attempts < 3
                    ? new DatabaseUpgradeResult([], successful: false, error: new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected), errorScript: null)
                    : new DatabaseUpgradeResult([], successful: true, error: null, errorScript: null);
            },
            CancellationToken.None);

        result.Successful.Should().BeTrue();
        attempts.Should().Be(3);
    }

    [UnitTest]
    public async Task ExecuteUpgradeWithDeadlockRetryAsync_WhenWrappedDeadlockExhaustsRetries_ReturnsFailedResult()
    {
        var attempts = 0;

        var result = await PostgresFixture.ExecuteUpgradeWithDeadlockRetryAsync(
            RunWithRetryAsync,
            () =>
            {
                attempts++;
                var wrapped = new InvalidOperationException(
                    "DbUp wrapper",
                    new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected));
                return new DatabaseUpgradeResult([], successful: false, error: wrapped, errorScript: null);
            },
            CancellationToken.None);

        result.Successful.Should().BeFalse();
        PostgresFixture.FindTransientLockFailure(result.Error).Should().NotBeNull();
        attempts.Should().Be(4);
    }

    [UnitTest]
    public async Task ExecuteUpgradeWithDeadlockRetryAsync_WhenFailureIsNonTransient_DoesNotRetry()
    {
        var attempts = 0;

        var result = await PostgresFixture.ExecuteUpgradeWithDeadlockRetryAsync(
            RunWithRetryAsync,
            () =>
            {
                attempts++;
                return new DatabaseUpgradeResult(
                    [],
                    successful: false,
                    error: new PostgresException("relation does not exist", "ERROR", "ERROR", PostgresErrorCodes.UndefinedTable),
                    errorScript: null);
            },
            CancellationToken.None);

        result.Successful.Should().BeFalse();
        attempts.Should().Be(1);
    }

    private static async Task RunWithRetryAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await action();
                return;
            }
            catch (PostgresException ex) when (attempt < maxAttempts && ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
            {
                // Mirrors PostgresFixture.RunUnderSchemaMutationLockAsync retry behavior.
            }
        }
    }
}
