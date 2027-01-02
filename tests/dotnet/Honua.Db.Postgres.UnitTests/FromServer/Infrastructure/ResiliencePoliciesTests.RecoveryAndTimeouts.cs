// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.HealthCheck;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Infrastructure.Resilience;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Polly;
using Polly.CircuitBreaker;

namespace Honua.Server.Tests.Infrastructure;

public sealed partial class ResiliencePoliciesTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ConnectionDefaults_CircuitBreakDuration_IsShortenedWithJitter()
    {
        var defaults = ResiliencePolicies.ConnectionDefaults;
        defaults.CircuitBreakDuration.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(10));
        defaults.JitterPercentage.Should().BeGreaterThan(0);

        var samples = Enumerable.Range(0, 32).Select(_ => defaults.GetCircuitBreakDuration()).ToArray();
        var minExpected = TimeSpan.FromMilliseconds(defaults.CircuitBreakDuration.TotalMilliseconds * (1.0 - defaults.JitterPercentage));
        var maxExpected = TimeSpan.FromMilliseconds(defaults.CircuitBreakDuration.TotalMilliseconds * (1.0 + defaults.JitterPercentage));

        samples.Should().OnlyContain(duration => duration >= minExpected && duration <= maxExpected);
        samples.Distinct().Count().Should().BeGreaterThan(1, "jitter should spread half-open probes across replicas");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ConnectionRetryPolicy_OpenCircuitBreaker_ReportsShortenedRetryAfter()
    {
        using var dataSource = NpgsqlDataSource.Create(FakeConnectionString1);
        await TripBreakerAsync(ResiliencePolicies.GetConnectionRetryPolicy(dataSource), new TimeoutException("synthetic failure"));

        var provider = new PostgresDatabaseConnectionProvider(dataSource, NullLogger<PostgresDatabaseConnectionProvider>.Instance);
        using var cachingProvider = new CachingDatabaseConnectionProvider(dataSource, NullLogger<CachingDatabaseConnectionProvider>.Instance);

        provider.Should().BeAssignableTo<IDirectHealthProbeConnectionProvider>();
        cachingProvider.Should().BeAssignableTo<IDirectHealthProbeConnectionProvider>();

        var open = () => provider.OpenConnectionAsync();
        var ex = await open.Should().ThrowAsync<ServiceUnavailableException>();
        ex.Which.RetryAfterSeconds.Should().BeInRange(1, 10);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PostgresDatabaseHealthChecker_WhenSharedCircuitBreakerIsOpen_ProbesRecoveryAndResetsBreaker()
    {
        using var dataSource = NpgsqlDataSource.Create(FakeConnectionString1);
        var sharedPolicy = ResiliencePolicies.GetConnectionRetryPolicy(dataSource);
        await TripBreakerAsync(sharedPolicy, new TimeoutException("failover outage"));

        var provider = new BreakerBackedHealthProbeProvider(dataSource, static () => new ScalarProbeConnection());
        var checker = new PostgresDatabaseHealthChecker(provider, NullLogger<PostgresDatabaseHealthChecker>.Instance);

        var normalOpen = () => provider.OpenConnectionAsync();
        await normalOpen.Should().ThrowAsync<BrokenCircuitException>();

        var healthy = await checker.IsDatabaseHealthyAsync();

        healthy.Should().BeTrue("health checks must bypass the open request breaker to detect recovery");
        var recovered = await sharedPolicy.ExecuteAsync(
            async _ =>
            {
                await Task.Yield();
                return "recovered";
            },
            ResiliencePolicies.CreateRetryContext());
        recovered.Should().Be("recovered");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PostgresDatabaseHealthChecker_WhenDirectProbeFails_LeavesOpenBreakerTripped()
    {
        using var dataSource = NpgsqlDataSource.Create(FakeConnectionString1);
        var sharedPolicy = ResiliencePolicies.GetConnectionRetryPolicy(dataSource);
        await TripBreakerAsync(sharedPolicy, new TimeoutException("failover outage"));

        var provider = new BreakerBackedHealthProbeProvider(
            dataSource,
            static () => throw new TimeoutException("database still unavailable"));
        var checker = new PostgresDatabaseHealthChecker(provider, NullLogger<PostgresDatabaseHealthChecker>.Instance);

        var healthy = await checker.IsDatabaseHealthyAsync();

        healthy.Should().BeFalse();
        var stillOpen = () => sharedPolicy.ExecuteAsync(
            async _ =>
            {
                await Task.Yield();
                return 0;
            },
            ResiliencePolicies.CreateRetryContext());
        await stillOpen.Should().ThrowAsync<BrokenCircuitException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ConnectionRetryPolicy_WrappedConnectTimeout_OpensCircuitBreaker_WhilePoolExhaustionDoesNot()
    {
        var connectPolicy = ResiliencePolicies.CreateFreshConnectionRetryPolicy();
        var connectTimeout = new NpgsqlException("Failed to connect to host", new TimeoutException("Connect timeout"));
        await TripBreakerAsync(connectPolicy, connectTimeout);

        var openAttempt = () => connectPolicy.ExecuteAsync(
            async _ => { await Task.Yield(); return 0; },
            ResiliencePolicies.CreateRetryContext());
        await openAttempt.Should().ThrowAsync<BrokenCircuitException>();

        var poolPolicy = ResiliencePolicies.CreateFreshConnectionRetryPolicy();
        var poolExhausted = new NpgsqlException("The connection pool has been exhausted.", new TimeoutException("Pool timeout"));
        for (var i = 0; i < 6; i++)
        {
            var act = () => poolPolicy.ExecuteAsync(
                async _ => { await Task.Yield(); throw poolExhausted; },
                ResiliencePolicies.CreateRetryContext());
            await act.Should().ThrowAsync<NpgsqlException>();
        }

        var healthy = await poolPolicy.ExecuteAsync(
            async _ => { await Task.Yield(); return "ok"; },
            ResiliencePolicies.CreateRetryContext());
        healthy.Should().Be("ok");
    }

    private static async Task TripBreakerAsync(IAsyncPolicy policy, Exception failure)
    {
        for (var i = 0; i < 3; i++)
        {
            try
            {
                await policy.ExecuteAsync(
                    async _ =>
                    {
                        await Task.Yield();
                        throw failure;
                    },
                    ResiliencePolicies.CreateRetryContext());
            }
            catch (BrokenCircuitException)
            {
                break;
            }
            catch (Exception ex) when (ReferenceEquals(ex, failure))
            {
            }
        }
    }

    private sealed class BreakerBackedHealthProbeProvider(NpgsqlDataSource dataSource, Func<DbConnection> openProbeConnection)
        : IAdoNetDatabaseConnectionProvider, IDirectHealthProbeConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => ResiliencePolicies.GetConnectionRetryPolicy(dataSource).ExecuteAsync<DbConnection>(
                async (_, _) =>
                {
                    await Task.Yield();
                    return new ScalarProbeConnection();
                },
                ResiliencePolicies.CreateRetryContext(),
                cancellationToken);

        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task<DirectHealthProbeLease> OpenHealthProbeConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = openProbeConnection();
            return Task.FromResult(new DirectHealthProbeLease(
                connection,
                () => ResiliencePolicies.ResetConnectionCircuitBreaker(dataSource)));
        }
    }

    private sealed class ScalarProbeConnection : DbConnection
    {
        private string _connectionString = string.Empty;

        [AllowNull]
        public override string ConnectionString
        {
            get => _connectionString;
            set => _connectionString = value ?? string.Empty;
        }

        public override string Database => "test";

        public override string DataSource => "fake";

        public override string ServerVersion => "16.0";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName)
        {
        }

        public override void Close()
        {
        }

        public override void Open()
        {
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => new ScalarProbeCommand(this);
    }

    private sealed class ScalarProbeCommand(DbConnection connection) : DbCommand
    {
        private string _commandText = string.Empty;

        [AllowNull]
        public override string CommandText
        {
            get => _commandText;
            set => _commandText = value ?? string.Empty;
        }

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; } = CommandType.Text;

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; } = connection;

        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override int ExecuteNonQuery() => 0;

        public override object ExecuteScalar() => 1;

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
            => Task.FromResult<object?>(1);

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            => throw new NotSupportedException();
    }
}
