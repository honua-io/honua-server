// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Resilience;

[Protocol(TestProtocols.Health)]
public sealed class ConcurrentMigrationRecoveryIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [IntegrationTest]
    [Operation(Operations.HealthCheck)]
    [Endpoint("GET /healthz/ready")]
    public async Task DatabaseRecovery_TwoDegradedReplicasRecoverConcurrently_BothTransitionToReadyWithSingleApply()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync(nameof(ConcurrentMigrationRecoveryIntegrationTests));
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        try
        {
            var assembly = new InMemoryMigrationAssembly(
                "Honua.Synthetic.Recovery",
                ("001_create_recovery_log.sql", "CREATE TABLE public.recovery_runs (id SERIAL PRIMARY KEY);"),
                ("002_slow_record.sql", "SELECT pg_sleep(0.8); INSERT INTO public.recovery_runs DEFAULT VALUES;"));

            using var replicaA = CreateDegradedReplica(connectionString, assembly);
            using var replicaB = CreateDegradedReplica(connectionString, assembly);

            await RecoverBothReplicasAsync(replicaA, replicaB);
            await AssertSingleApplyStateAsync(connectionString);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private static async Task RecoverBothReplicasAsync(ReplicaHarness replicaA, ReplicaHarness replicaB)
    {
        await Task.WhenAll(
            replicaA.Recovery.StartAsync(CancellationToken.None),
            replicaB.Recovery.StartAsync(CancellationToken.None));
        await WaitForAsync(() => replicaA.Context.IsRecovered && replicaB.Context.IsRecovered);
        await Task.WhenAll(
            replicaA.Recovery.StopAsync(CancellationToken.None),
            replicaB.Recovery.StopAsync(CancellationToken.None));

        replicaA.Context.RecoveryFailure.Should().BeNull();
        replicaB.Context.RecoveryFailure.Should().BeNull();
        replicaA.MigrationState.IsReady.Should().BeTrue();
        replicaB.MigrationState.IsReady.Should().BeTrue();
    }

    private static async Task AssertSingleApplyStateAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var rowCommand = new NpgsqlCommand("SELECT count(*) FROM public.recovery_runs", connection);
        ((long)(await rowCommand.ExecuteScalarAsync())!).Should().Be(1);
        await using var journalCommand = new NpgsqlCommand("SELECT count(*) FROM public.schema_versions", connection);
        ((long)(await journalCommand.ExecuteScalarAsync())!).Should().Be(2);
    }

    private static ReplicaHarness CreateDegradedReplica(string connectionString, Assembly assembly)
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(migrationsPending: true, migrationsAssembly: assembly);
        var runner = new PostgresDatabaseMigrationRunner(
            Substitute.For<IDatabaseSchemaGuard>(),
            ServerCoreSchemaMigrations.Manifest);
        var config = new ReplicaHarnessConfig(
            runner,
            BuildConfiguration(connectionString),
            new StartupResilienceOptions
            {
                RetryBaseDelay = TimeSpan.FromMilliseconds(25),
                RetryMaxDelay = TimeSpan.FromMilliseconds(100),
            });
        return new ReplicaHarness(context, new MigrationState(), config);
    }

    internal static IConfiguration BuildConfiguration(string connectionString)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString,
            })
            .Build();

    internal static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        condition().Should().BeTrue("degraded recovery must complete within the test window");
    }

    private sealed record ReplicaHarnessConfig(
        IDatabaseMigrationRunner Runner,
        IConfiguration Configuration,
        StartupResilienceOptions Options);

    private sealed class ReplicaHarness : IDisposable
    {
        private readonly ServiceProvider _services;

        public ReplicaHarness(
            DegradedStartupContext context,
            MigrationState migrationState,
            ReplicaHarnessConfig config)
        {
            Context = context;
            MigrationState = migrationState;
            _services = new ServiceCollection()
                .AddSingleton(config.Runner)
                .BuildServiceProvider();
            Recovery = new DatabaseRecoveryBackgroundService(
                context,
                migrationState,
                new DatabaseCompatibilityState(),
                config.Configuration,
                config.Options,
                _services,
                NullLogger<DatabaseRecoveryBackgroundService>.Instance);
        }

        public DegradedStartupContext Context { get; }

        public MigrationState MigrationState { get; }

        public DatabaseRecoveryBackgroundService Recovery { get; }

        public void Dispose()
        {
            Recovery.Dispose();
            _services.Dispose();
        }
    }
}

[Protocol(TestProtocols.Health)]
public sealed class MigrationLockTimeoutRecoveryUnitTests
{
    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task DatabaseRecovery_MigrationLockTimeoutSqlState55P03_RetriesWithoutAbandoningAndRecovers()
    {
        var lockTimeout = new PostgresException("lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable);
        await AssertRecoveryRetriesTransientMigrationFailureAsync(lockTimeout);
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task DatabaseRecovery_AdvisoryLockWaitTimeoutWithQueryCanceledInner_RetriesWithoutAbandoningAndRecovers()
    {
        var queryCanceled = new PostgresException("canceled", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled);
        var lockTimeout = new MigrationAdvisoryLockTimeoutException(
            PostgresMigrationAdvisoryLock.FormatTimeoutMessage(TimeSpan.FromMinutes(5)),
            queryCanceled);
        await AssertRecoveryRetriesTransientMigrationFailureAsync(lockTimeout);
    }

    private static async Task AssertRecoveryRetriesTransientMigrationFailureAsync(Exception firstAttemptError)
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(migrationsPending: true, Assembly.GetExecutingAssembly());
        var state = new MigrationState();
        var attempts = 0;
        var runner = Substitute.For<IDatabaseMigrationRunner>();
        runner.RunMigrationsAsync(Arg.Any<string>(), Arg.Any<Assembly>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref attempts) == 1
                ? Task.FromResult(DatabaseMigrationResult.Failed(firstAttemptError, firstAttemptError.Message))
                : Task.FromResult(DatabaseMigrationResult.Succeeded([])));

        using var services = new ServiceCollection().AddSingleton(runner).BuildServiceProvider();
        using var recovery = CreateRecoveryService(context, state, services);
        await recovery.StartAsync(CancellationToken.None);
        await ConcurrentMigrationRecoveryIntegrationTests.WaitForAsync(() => context.IsRecovered);
        await recovery.StopAsync(CancellationToken.None);

        attempts.Should().Be(2);
        context.RecoveryFailure.Should().BeNull();
        state.IsReady.Should().BeTrue();
    }

    private static DatabaseRecoveryBackgroundService CreateRecoveryService(
        DegradedStartupContext context,
        MigrationState state,
        IServiceProvider services)
        => new(
            context,
            state,
            new DatabaseCompatibilityState(),
            ConcurrentMigrationRecoveryIntegrationTests.BuildConfiguration("Host=unused;Database=unused"),
            new StartupResilienceOptions
            {
                RetryBaseDelay = TimeSpan.FromMilliseconds(10),
                RetryMaxDelay = TimeSpan.FromMilliseconds(25),
            },
            services,
            NullLogger<DatabaseRecoveryBackgroundService>.Instance);
}
