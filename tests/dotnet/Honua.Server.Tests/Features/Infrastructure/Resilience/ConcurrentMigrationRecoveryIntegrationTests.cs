// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text;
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

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var rowCommand = new NpgsqlCommand("SELECT count(*) FROM public.recovery_runs", connection);
            ((long)(await rowCommand.ExecuteScalarAsync())!).Should().Be(1);
            await using var journalCommand = new NpgsqlCommand("SELECT count(*) FROM public.schema_versions", connection);
            ((long)(await journalCommand.ExecuteScalarAsync())!).Should().Be(2);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private static ReplicaHarness CreateDegradedReplica(string connectionString, Assembly assembly)
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(migrationsPending: true, migrationsAssembly: assembly);
        var state = new MigrationState();
        var runner = new PostgresDatabaseMigrationRunner(
            Substitute.For<IDatabaseSchemaGuard>(),
            ServerCoreSchemaMigrations.Manifest);
        var services = new ServiceCollection()
            .AddSingleton<IDatabaseMigrationRunner>(runner)
            .BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString,
            })
            .Build();
        var options = new StartupResilienceOptions
        {
            RetryBaseDelay = TimeSpan.FromMilliseconds(25),
            RetryMaxDelay = TimeSpan.FromMilliseconds(100),
        };
        return new ReplicaHarness(context, state, services, configuration, options);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        condition().Should().BeTrue("both degraded replicas must finish recovery within the test window");
    }

    private sealed class ReplicaHarness : IDisposable
    {
        private readonly ServiceProvider _services;

        public ReplicaHarness(
            DegradedStartupContext context,
            MigrationState migrationState,
            ServiceProvider services,
            IConfiguration configuration,
            StartupResilienceOptions options)
        {
            Context = context;
            MigrationState = migrationState;
            _services = services;
            Recovery = new DatabaseRecoveryBackgroundService(
                context,
                migrationState,
                new DatabaseCompatibilityState(),
                configuration,
                options,
                services,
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

    private sealed class InMemoryMigrationAssembly : Assembly
    {
        private readonly AssemblyName _name;
        private readonly Dictionary<string, string> _scripts;

        public InMemoryMigrationAssembly(string assemblyName, params (string Name, string Sql)[] scripts)
        {
            _name = new AssemblyName(assemblyName);
            _scripts = scripts.ToDictionary(
                script => $"{assemblyName}.Migrations.{script.Name}",
                script => script.Sql,
                StringComparer.Ordinal);
        }

        public override AssemblyName GetName() => _name;

        public override string[] GetManifestResourceNames() => [.. _scripts.Keys];

        public override Stream? GetManifestResourceStream(string name)
            => _scripts.TryGetValue(name, out var sql)
                ? new MemoryStream(Encoding.UTF8.GetBytes(sql))
                : null;
    }
}

[Protocol(TestProtocols.Health)]
public sealed class MigrationLockTimeoutRecoveryUnitTests
{
    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task DatabaseRecovery_MigrationLockTimeoutSqlState55P03_RetriesWithoutAbandoningAndRecovers()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(migrationsPending: true, Assembly.GetExecutingAssembly());
        var state = new MigrationState();
        var attempts = 0;
        var runner = Substitute.For<IDatabaseMigrationRunner>();
        runner.RunMigrationsAsync(Arg.Any<string>(), Arg.Any<Assembly>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    var lockTimeout = new PostgresException("lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable);
                    return Task.FromResult(DatabaseMigrationResult.Failed(lockTimeout, "lock timeout"));
                }

                return Task.FromResult(DatabaseMigrationResult.Succeeded([]));
            });

        using var services = new ServiceCollection().AddSingleton(runner).BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=unused;Database=unused",
            })
            .Build();
        var options = new StartupResilienceOptions
        {
            RetryBaseDelay = TimeSpan.FromMilliseconds(10),
            RetryMaxDelay = TimeSpan.FromMilliseconds(25),
        };
        using var recovery = new DatabaseRecoveryBackgroundService(
            context,
            state,
            new DatabaseCompatibilityState(),
            configuration,
            options,
            services,
            NullLogger<DatabaseRecoveryBackgroundService>.Instance);

        await recovery.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!context.IsRecovered && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        await recovery.StopAsync(CancellationToken.None);

        context.IsRecovered.Should().BeTrue();
        attempts.Should().Be(2);
        context.RecoveryFailure.Should().BeNull();
        state.IsReady.Should().BeTrue();
    }
}
