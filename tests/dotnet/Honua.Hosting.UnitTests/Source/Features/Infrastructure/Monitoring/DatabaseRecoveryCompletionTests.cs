// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class DatabaseRecoveryCompletionTests
{
    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_MissingDeferredMigrationOrSchemaService_NeverDeclaresReady(bool migrations)
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(migrations, Assembly.GetExecutingAssembly(), schemaGuardPending: !migrations);
        var state = new MigrationState();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var recovery = Service(context, state, services, new StartupResilienceOptions());

        await recovery.StartAsync(CancellationToken.None);
        await WaitForAsync(() => context.RecoveryFailure is not null);
        context.IsAwaitingDatabase.Should().BeTrue();
        context.IsRecovered.Should().BeFalse();
        state.IsReady.Should().BeFalse();
        await recovery.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task Recovery_BackgroundMigrationsDisabled_WaitsForVerifiedExternalSchemaWithoutRunningMigrations()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(true, Assembly.GetExecutingAssembly());
        var state = new MigrationState();
        var schemaReady = false;
        var guard = Substitute.For<IDatabaseSchemaGuard>();
        guard.VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
            Volatile.Read(ref schemaReady) ? Task.CompletedTask : Task.FromException(new DatabaseSchemaFloorException(
                "001_Initial.sql", DatabaseSchemaFloorFailureKind.MigrationNotApplied, "Migration is pending.")));
        var runner = Substitute.For<IDatabaseMigrationRunner>();
        using var services = new ServiceCollection().AddSingleton(guard).AddSingleton(runner).BuildServiceProvider();
        using var recovery = Service(context, state, services, new StartupResilienceOptions
        {
            RetryMigrationsInBackground = false,
            RetryBaseDelay = TimeSpan.FromMilliseconds(10),
            RetryMaxDelay = TimeSpan.FromMilliseconds(25)
        });

        await recovery.StartAsync(CancellationToken.None);
        await WaitForAsync(() => context.ReasonCode == ReadinessReasonCodes.SchemaFloor);
        context.IsAwaitingDatabase.Should().BeTrue();
        state.IsReady.Should().BeFalse();
        Volatile.Write(ref schemaReady, true);
        await WaitForAsync(() => context.IsRecovered);
        state.Status.Should().Be(MigrationLifecycleStatus.Skipped);
        await runner.DidNotReceive().RunMigrationsAsync(Arg.Any<string>(), Arg.Any<Assembly>(), Arg.Any<CancellationToken>());
        await recovery.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task ReadinessProbeRecovery_OnLambda_RecoversOnceSchemaIsCurrent()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(false, Assembly.GetExecutingAssembly(), schemaGuardPending: true);
        var state = new MigrationState();
        var schemaReady = false;
        var guard = Substitute.For<IDatabaseSchemaGuard>();
        guard.VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
            Volatile.Read(ref schemaReady) ? Task.CompletedTask : Task.FromException(new DatabaseSchemaFloorException(
                "031_CreateMetadataV2Snapshot.sql", DatabaseSchemaFloorFailureKind.MigrationNotApplied, "Migration is pending.")));
        using var services = new ServiceCollection().AddSingleton(guard).BuildServiceProvider();
        using var recovery = Service(context, state, services, new StartupResilienceOptions(), lambda: true);

        recovery.RecoversOnReadinessProbe.Should().BeTrue();
        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeFalse();
        context.ReasonCode.Should().Be(ReadinessReasonCodes.SchemaFloor);
        context.RecoveryFailure.Should().BeNull();

        Volatile.Write(ref schemaReady, true);
        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeTrue();
        context.IsRecovered.Should().BeTrue();
        state.Status.Should().Be(MigrationLifecycleStatus.Skipped);
    }

    [UnitTest]
    public async Task ReadinessProbeRecovery_OffLambda_LeavesRecoveryToTheBackgroundLoop()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(false, Assembly.GetExecutingAssembly(), schemaGuardPending: true);
        var guard = Substitute.For<IDatabaseSchemaGuard>();
        using var services = new ServiceCollection().AddSingleton(guard).BuildServiceProvider();
        using var recovery = Service(context, new MigrationState(), services, new StartupResilienceOptions());

        recovery.RecoversOnReadinessProbe.Should().BeFalse();
        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeFalse();
        await guard.DidNotReceive().VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadinessProbeRecovery_BudgetExhausted_StaysRetryable(bool surfacesAsCancellation)
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(false, Assembly.GetExecutingAssembly(), schemaGuardPending: true);
        var guard = Substitute.For<IDatabaseSchemaGuard>();
        guard.VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var token = call.ArgAt<CancellationToken>(1);
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException) when (!surfacesAsCancellation)
            {
                throw new InvalidOperationException("connect aborted");
            }
        });
        using var services = new ServiceCollection().AddSingleton(guard).BuildServiceProvider();
        using var recovery = Service(context, new MigrationState(), services, new StartupResilienceOptions(), lambda: true);

        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None))
            .Should().BeFalse();
        context.IsAwaitingDatabase.Should().BeTrue();
        context.RecoveryFailure.Should().BeNull();
    }

    [UnitTest]
    public async Task Recovery_WithDeferredCheck_RunsCheckAfterSchemaGuardAndMarksRecovered()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(false, Assembly.GetExecutingAssembly(), schemaGuardPending: true);
        var state = new MigrationState();
        var guard = Substitute.For<IDatabaseSchemaGuard>();
        guard.VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var deferredValidated = false;
        using var services = new ServiceCollection()
            .AddSingleton(guard)
            .AddSingleton(new DeferredDatabaseRecoveryCheck(() => deferredValidated = true))
            .BuildServiceProvider();
        using var recovery = Service(context, state, services, new StartupResilienceOptions(), lambda: true);

        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeTrue();
        deferredValidated.Should().BeTrue();
        context.IsRecovered.Should().BeTrue();
        context.RecoveryFailure.Should().BeNull();
    }

    [UnitTest]
    public async Task Recovery_WhenDeferredCheckFailsWithNonTransientError_AbandonsRecovery()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(false, Assembly.GetExecutingAssembly(), schemaGuardPending: true);
        var state = new MigrationState();
        var guard = Substitute.For<IDatabaseSchemaGuard>();
        guard.VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        using var services = new ServiceCollection()
            .AddSingleton(guard)
            .AddSingleton(new DeferredDatabaseRecoveryCheck(() =>
                throw new InvalidOperationException("Key ring wrapped with a different secret.")))
            .BuildServiceProvider();
        using var recovery = Service(context, state, services, new StartupResilienceOptions(), lambda: true);

        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeFalse();
        context.IsRecovered.Should().BeFalse();
        context.IsAwaitingDatabase.Should().BeTrue();
        context.RecoveryFailure.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public async Task Recovery_WhenDeferredCheckFailsWithTransientError_RetriesUntilCheckSucceeds()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(false, Assembly.GetExecutingAssembly(), schemaGuardPending: true);
        var state = new MigrationState();
        var guard = Substitute.For<IDatabaseSchemaGuard>();
        guard.VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var attempts = 0;
        using var services = new ServiceCollection()
            .AddSingleton(guard)
            .AddSingleton(new DeferredDatabaseRecoveryCheck(() =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new TimeoutException("transient database timeout");
                }
            }))
            .BuildServiceProvider();
        using var recovery = Service(context, state, services, new StartupResilienceOptions(), lambda: true);

        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeFalse();
        context.RecoveryFailure.Should().BeNull();

        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeTrue();
        attempts.Should().Be(2);
        context.IsRecovered.Should().BeTrue();
    }

    [UnitTest]
    public async Task Recovery_WhenCustodyPreflightIsTransient_RetriesBeforeMigrationAndReadiness()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(migrationsPending: true, Assembly.GetExecutingAssembly());
        var steps = new List<string>();
        using var services = CreateCustodyRecoveryServices(
            context, steps, new DeferredDatabaseUnavailableException("connection timeout"));
        using var recovery = Service(context, new MigrationState(), services, new StartupResilienceOptions(), lambda: true);

        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeFalse();
        steps.Should().Equal("validate custody");
        context.IsAwaitingDatabase.Should().BeTrue();
        context.RecoveryFailure.Should().BeNull();

        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeTrue();
        steps.Should().Equal("validate custody", "validate custody", "migrate", "verify migrated ring");
        context.IsRecovered.Should().BeTrue();
    }

    [UnitTest]
    public async Task Recovery_WhenCustodyPreflightPermanentlyFails_KeepsMigrationAndReadinessBlocked()
    {
        var context = new DegradedStartupContext();
        context.MarkDegraded(migrationsPending: true, Assembly.GetExecutingAssembly());
        var steps = new List<string>();
        using var services = CreateCustodyRecoveryServices(
            context, steps, new InvalidOperationException("The original wrapping key is required."));
        using var recovery = Service(context, new MigrationState(), services, new StartupResilienceOptions(), lambda: true);

        (await recovery.TryRecoverOnReadinessProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeFalse();
        steps.Should().Equal("validate custody");
        context.IsAwaitingDatabase.Should().BeTrue();
        context.RecoveryFailure.Should().NotBeNullOrWhiteSpace();
    }

    private static ServiceProvider CreateCustodyRecoveryServices(
        DegradedStartupContext context, List<string> steps, Exception initialFailure)
    {
        var runner = Substitute.For<IDatabaseMigrationRunner>();
        runner.RunMigrationsAsync(Arg.Any<string>(), Arg.Any<Assembly>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                steps.Add("migrate");
                return Task.FromResult(DatabaseMigrationResult.Succeeded([]));
            });
        return new ServiceCollection()
            .AddSingleton(runner)
            .AddSingleton(new DeferredDatabaseRecoveryCheck(() =>
            {
                context.IsAwaitingDatabase.Should().BeTrue();
                steps.Add("verify migrated ring");
            }))
            .AddSingleton(new DeferredDatabaseRecoveryCheck(_ =>
            {
                steps.Add("validate custody");
                return steps.Count == 1 ? Task.FromException(initialFailure) : Task.CompletedTask;
            }, DeferredDatabaseRecoveryStage.PreMigration))
            .BuildServiceProvider();
    }

    [UnitTest]
    public async Task Recovery_WhenMigrationHitsLockTimeout_RetriesAndRecoversWhenPeerCompletesAsNoOp()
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
                    var lockTimeout = new TimeoutException("Timed out waiting 5 minute(s) for database migration lock.");
                    return Task.FromResult(DatabaseMigrationResult.Failed(lockTimeout, lockTimeout.Message));
                }

                return Task.FromResult(DatabaseMigrationResult.Succeeded([]));
            });

        using var services = new ServiceCollection().AddSingleton(runner).BuildServiceProvider();
        using var recovery = Service(context, state, services, new StartupResilienceOptions
        {
            RetryBaseDelay = TimeSpan.FromMilliseconds(10),
            RetryMaxDelay = TimeSpan.FromMilliseconds(25),
        });

        await recovery.StartAsync(CancellationToken.None);
        await WaitForAsync(() => context.IsRecovered);
        await recovery.StopAsync(CancellationToken.None);

        attempts.Should().Be(2);
        context.RecoveryFailure.Should().BeNull();
        context.IsAwaitingDatabase.Should().BeFalse();
        state.IsReady.Should().BeTrue();
    }

    private static DatabaseRecoveryBackgroundService Service(DegradedStartupContext context, MigrationState state,
        IServiceProvider services, StartupResilienceOptions options, bool lambda = false)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=unused;Database=unused"
        };
        if (lambda)
        {
            settings[StartupDatabasePreflight.AwsLambdaFunctionNameKey] = "honua-api";
        }

        return new(context, state, new DatabaseCompatibilityState(),
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            options, services, NullLogger<DatabaseRecoveryBackgroundService>.Instance);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        condition().Should().BeTrue("the bounded recovery observation must complete");
    }
}
