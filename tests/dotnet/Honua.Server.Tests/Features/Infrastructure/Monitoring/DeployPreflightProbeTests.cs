// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.HealthCheck;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class DeployPreflightProbeTests
{
    [Fact]
    public async Task ProbeAsync_WhenConnectionStringIsSecretReference_ResolvesBeforePlanning()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "aws:secretsmanager:test-db"
            })
            .Build();
        var migrationRunner = new CapturingMigrationRunner();
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();

        var probe = new DeployPreflightProbe(
            configuration,
            new StubReadinessCheckService(),
            migrationRunner,
            migrationState,
            new DatabaseCompatibilityState(),
            NullLogger<DeployPreflightProbe>.Instance,
            new StubConnectionSecretResolver("aws:secretsmanager:test-db", "Host=resolved;Database=honua;Username=test;Password=secret"));

        var snapshot = await probe.ProbeAsync();

        snapshot.ReadyForCoordinatedDeploy.Should().BeTrue();
        snapshot.Migration.PlanAvailable.Should().BeTrue();
        migrationRunner.LastConnectionString.Should().Be("Host=resolved;Database=honua;Username=test;Password=secret");
    }

    [Fact]
    public async Task ProbeAsync_WhenSecretResolutionFails_ReturnsPlanErrorWithoutThrowing()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "aws:secretsmanager:test-db"
            })
            .Build();
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();

        var probe = new DeployPreflightProbe(
            configuration,
            new StubReadinessCheckService(),
            new CapturingMigrationRunner(),
            migrationState,
            new DatabaseCompatibilityState(),
            NullLogger<DeployPreflightProbe>.Instance,
            new ThrowingConnectionSecretResolver());

        var snapshot = await probe.ProbeAsync();

        snapshot.ReadyForCoordinatedDeploy.Should().BeFalse();
        snapshot.Migration.PlanAvailable.Should().BeFalse();
        snapshot.Migration.PlanError.Should().Be("Migration planning is temporarily unavailable.");
    }

    [Fact]
    public async Task ProbeAsync_WhenPendingContractMigration_BlocksCoordinatedDeploy()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=db;Database=honua;Username=test;Password=secret"
            })
            .Build();
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();

        // A pending, annotated (reviewed) contract migration: it is rollout-safe to apply in a
        // dedicated contract step, but it must NOT ride along a rolling deploy.
        var contract = MigrationSafetyClassifier.Classify(
            "099_drop_legacy.sql",
            """
            -- honua:compatibility-review reason=legacy column removed after v2 contract phase
            ALTER TABLE honua.layers DROP COLUMN legacy_name;
            """);
        contract.Classification.Should().Be(MigrationSafetyClassification.ContractAnnotated);

        var plan = DatabaseMigrationPlan.Succeeded(
            pendingScripts: new[] { contract.ScriptName },
            executedButNotDiscoveredScripts: null,
            pendingScriptClassifications: new[] { contract });

        var probe = new DeployPreflightProbe(
            configuration,
            new StubReadinessCheckService(),
            new FixedPlanMigrationRunner(plan),
            migrationState,
            new DatabaseCompatibilityState(),
            NullLogger<DeployPreflightProbe>.Instance);

        var snapshot = await probe.ProbeAsync();

        snapshot.ReadyForCoordinatedDeploy.Should().BeFalse();
        snapshot.Migration.HasPendingContractScripts.Should().BeTrue();
        snapshot.Migration.PendingContractScripts.Should().Contain("099_drop_legacy.sql");
        snapshot.Message.Should().Contain("contract-phase");
    }

    [UnitTest]
    public async Task ProbeAsync_BackgroundCallers_ReuseAFreshPlanUntilItAgesOrMigrationsRun()
    {
        var clock = new ManualClock();
        var migrationRunner = new CapturingMigrationRunner();
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();
        var cache = new DeployPreflightMigrationPlanCache(clock);
        var maxAge = DeployPreflightProbe.BackgroundMigrationPlanMaxAge;

        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync(maxAge);
        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync(maxAge);
        migrationRunner.PlanCount.Should().Be(1, "a second scope within the max age reuses the plan");

        clock.Advance(maxAge + TimeSpan.FromSeconds(1));
        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync(maxAge);
        migrationRunner.PlanCount.Should().Be(2, "an aged plan is read again");

        migrationState.MarkSucceeded();
        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync(maxAge);
        migrationRunner.PlanCount.Should().Be(3, "migration work invalidates the plan even when the status reads the same");
    }

    [UnitTest]
    public async Task ProbeAsync_BackgroundCallers_ReadAgainForAnotherDatabaseOrAfterAFailedRead()
    {
        var migrationRunner = new CapturingMigrationRunner();
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();
        var cache = new DeployPreflightMigrationPlanCache(new ManualClock());
        var maxAge = DeployPreflightProbe.BackgroundMigrationPlanMaxAge;

        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync(maxAge);
        var otherDatabase = new DeployPreflightProbe(
            DatabaseAt("Host=other;Database=honua"),
            new StubReadinessCheckService(),
            migrationRunner,
            migrationState,
            new DatabaseCompatibilityState(),
            NullLogger<DeployPreflightProbe>.Instance,
            migrationPlanCache: cache);
        await otherDatabase.ProbeAsync(maxAge);
        migrationRunner.PlanCount.Should().Be(2, "a different connection string is a different database");

        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync();
        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync(maxAge);
        migrationRunner.PlanCount.Should().Be(3, "the fresh read is cached for background callers");

        migrationRunner.NextPlan = DatabaseMigrationPlan.Failed(new InvalidOperationException("journal unreadable"));
        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync();
        migrationRunner.NextPlan = DatabaseMigrationPlan.Succeeded();
        var snapshot = await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync(maxAge);

        migrationRunner.PlanCount.Should().Be(5, "a failed read clears the cached plan");
        snapshot.Migration.PlanAvailable.Should().BeTrue();
    }

    [UnitTest]
    public async Task ProbeAsync_DeployDecisions_AlwaysReadAFreshPlan()
    {
        var migrationRunner = new CapturingMigrationRunner();
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();
        var cache = new DeployPreflightMigrationPlanCache(new ManualClock());

        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync(DeployPreflightProbe.BackgroundMigrationPlanMaxAge);
        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync();
        await CachingProbe(migrationRunner, migrationState, cache).ProbeAsync();

        migrationRunner.PlanCount.Should().Be(3);
    }

    [UnitTest]
    public async Task ProbeAsync_WhenCanceled_RethrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();
        var migrationRunner = Substitute.For<IDatabaseMigrationRunner>();
        migrationRunner.PlanMigrationsAsync(Arg.Any<string>(), Arg.Any<Assembly>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromCanceled<DatabaseMigrationPlan>(cts.Token));

        var probe = new DeployPreflightProbe(
            DatabaseAt("Host=db;Database=honua"),
            new StubReadinessCheckService(),
            migrationRunner,
            migrationState,
            new DatabaseCompatibilityState(),
            NullLogger<DeployPreflightProbe>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(cts.Token));
    }

    [UnitTest]
    public async Task ProbeAsync_WhenRunnerReturnsFailedPlanOnCancellation_RethrowsWithoutLoggingWarning()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();
        var logger = Substitute.For<ILogger<DeployPreflightProbe>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var failedOnCancel = DatabaseMigrationPlan.Failed(
            new OperationCanceledException(cts.Token),
            "Migration planning was canceled.");

        var probe = new DeployPreflightProbe(
            DatabaseAt("Host=db;Database=honua"),
            new StubReadinessCheckService(),
            new FixedPlanMigrationRunner(failedOnCancel),
            migrationState,
            new DatabaseCompatibilityState(),
            logger);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(cts.Token));
        logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log)).Should().BeEmpty();
    }

    [UnitTest]
    public async Task ProbeAsync_WhenPlanUnsuccessful_LogsUnderlyingException()
    {
        var migrationState = new MigrationState();
        migrationState.MarkSucceeded();
        var rootCause = new InvalidOperationException("journal table unreadable");
        var logger = Substitute.For<ILogger<DeployPreflightProbe>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);

        var probe = new DeployPreflightProbe(
            DatabaseAt("Host=db;Database=honua"),
            new StubReadinessCheckService(),
            new FixedPlanMigrationRunner(DatabaseMigrationPlan.Failed(rootCause, "Migration planning failed.")),
            migrationState,
            new DatabaseCompatibilityState(),
            logger);

        var snapshot = await probe.ProbeAsync();

        snapshot.Migration.PlanAvailable.Should().BeFalse();
        var logCall = Assert.Single(logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log));
        logCall.GetArguments()[0].Should().Be(LogLevel.Warning);
        logCall.GetArguments()[3].Should().BeSameAs(rootCause);
    }

    private static IConfiguration DatabaseAt(string connectionString)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString
            })
            .Build();

    private static DeployPreflightProbe CachingProbe(
        IDatabaseMigrationRunner migrationRunner,
        MigrationState migrationState,
        DeployPreflightMigrationPlanCache cache)
        => new(
            DatabaseAt("Host=db;Database=honua;Username=test;Password=secret"),
            new StubReadinessCheckService(),
            migrationRunner,
            migrationState,
            new DatabaseCompatibilityState(),
            NullLogger<DeployPreflightProbe>.Instance,
            migrationPlanCache: cache);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 21, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class StubReadinessCheckService : IReadinessCheckService
    {
        public Task<ReadinessResult> CheckReadinessAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ReadinessResult.Ready());
    }

    private sealed class FixedPlanMigrationRunner(DatabaseMigrationPlan plan) : IDatabaseMigrationRunner
    {
        public Task<DatabaseMigrationPlan> PlanMigrationsAsync(string connectionString, Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(plan);

        public Task<DatabaseMigrationResult> RunMigrationsAsync(string connectionString, Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseMigrationResult.Succeeded());
    }

    private sealed class CapturingMigrationRunner : IDatabaseMigrationRunner
    {
        public string? LastConnectionString { get; private set; }

        public int PlanCount { get; private set; }

        public DatabaseMigrationPlan NextPlan { get; set; } = DatabaseMigrationPlan.Succeeded();

        public Task<DatabaseMigrationPlan> PlanMigrationsAsync(string connectionString, Assembly migrationsAssembly, CancellationToken cancellationToken = default)
        {
            LastConnectionString = connectionString;
            PlanCount++;
            return Task.FromResult(NextPlan);
        }

        public Task<DatabaseMigrationResult> RunMigrationsAsync(string connectionString, Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseMigrationResult.Succeeded());
    }

    private sealed class StubConnectionSecretResolver(string secretRef, string resolvedConnectionString) : IConnectionSecretResolver
    {
        public string ProviderName => "aws";

        public Task<string?> ResolveSecretAsync(string candidate, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(candidate == secretRef ? resolvedConnectionString : null);

        public bool CanResolve(string candidate)
            => candidate == secretRef;

        public Task<string> ResolveConnectionStringAsync(string candidate, CancellationToken cancellationToken = default)
            => Task.FromResult(candidate == secretRef ? resolvedConnectionString : candidate);
    }

    private sealed class ThrowingConnectionSecretResolver : IConnectionSecretResolver
    {
        public string ProviderName => "aws";

        public Task<string?> ResolveSecretAsync(string secretRef, CancellationToken cancellationToken = default)
            => Task.FromException<string?>(new InvalidOperationException("resolver failure"));

        public bool CanResolve(string secretKey)
            => true;

        public Task<string> ResolveConnectionStringAsync(string secretRef, CancellationToken cancellationToken = default)
            => Task.FromException<string>(new InvalidOperationException("resolver failure"));
    }
}
