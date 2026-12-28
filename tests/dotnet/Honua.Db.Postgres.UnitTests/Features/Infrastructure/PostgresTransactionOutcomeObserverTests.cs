// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using NSubstitute;
using Polly.CircuitBreaker;

namespace Honua.Db.Postgres.UnitTests.Features.Infrastructure;

public sealed class PostgresTransactionOutcomeObserverTests
{
    [UnitTest]
    public async Task TryObserveCommitAsync_OpenCircuitServiceUnavailable_RetriesAndReturnsNull()
    {
        var attempts = 0;
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempts++;
                return Task.FromException<DbConnection>(
                    new ServiceUnavailableException("Database connection failed.", retryAfterSeconds: 30));
            });

        var observed = await PostgresTransactionOutcomeObserver.TryObserveCommitAsync(provider, "42");

        observed.Should().BeNull();
        attempts.Should().Be(6);
    }

    [UnitTest]
    public async Task TryObserveCommitAsync_BrokenCircuit_RetriesAndReturnsNull()
    {
        var attempts = 0;
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempts++;
                return Task.FromException<DbConnection>(new BrokenCircuitException("Circuit open."));
            });

        var observed = await PostgresTransactionOutcomeObserver.TryObserveCommitAsync(provider, "42");

        observed.Should().BeNull();
        attempts.Should().Be(6);
    }

    [UnitTest]
    public async Task RetryUnresolvedObservationAsync_TransientUnknownThenCommitted_ReturnsTrue()
    {
        var attempts = 0;

        var observed = await PostgresTransactionOutcomeObserver.RetryUnresolvedObservationAsync(
            () =>
            {
                attempts++;
                return Task.FromResult<bool?>(attempts == 3 ? true : null);
            },
            _ => Task.CompletedTask);

        observed.Should().BeTrue();
        attempts.Should().Be(3);
    }
}
