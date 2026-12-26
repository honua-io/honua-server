// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsHeartbeatHealthMetricsTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task SampleNotReadyAsync_AllSubsystemsDegraded_CapturesExpectedMetrics()
    {
        var now = new DateTimeOffset(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);
        await using var provider = await BuildDegradedProviderAsync(now);
        var sampler = new OpsHeartbeatHealthMetricsSampler(
            provider,
            new FixedTimeProvider(now),
            NullLogger<OpsHeartbeatHealthMetricsSampler>.Instance);

        var metrics = await sampler.SampleNotReadyAsync(CancellationToken.None);

        metrics.ReadinessHealthy.Should().BeFalse();
        metrics.MigrationFailed.Should().BeTrue();
        metrics.AlertDeliveryDegraded.Should().BeTrue();
        metrics.AlertDeliveryFailedCount.Should().Be(3);
        metrics.FailedJobsCount.Should().Be(1);
        metrics.QueueBacklogDepth.Should().Be(2);
        metrics.SelfCheckFailures.Should().Be(1, "Info release notices do not count as self-check failures");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task SampleReadyAsync_JobStoreFailsAndSelfChecksUnsampled_OmitsOptionalMetrics()
    {
        var alertHealth = Substitute.For<IAlertDispatchHealth>();
        alertHealth.IsDispatcherEnabled.Returns(false);

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(null, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var selfCheckSource = Substitute.For<IOpsSelfCheckSource>();
        selfCheckSource.CurrentVersion.Returns("1.0.0");
        using var selfChecks = new OpsSelfChecks(TimeProvider.System, selfCheckSource);

        var services = new ServiceCollection();
        services.AddSingleton(alertHealth);
        services.AddSingleton(jobStore);
        services.AddSingleton(selfChecks);
        await using var provider = services.BuildServiceProvider();
        var sampler = new OpsHeartbeatHealthMetricsSampler(
            provider,
            TimeProvider.System,
            NullLogger<OpsHeartbeatHealthMetricsSampler>.Instance);

        var metrics = await sampler.SampleReadyAsync(CancellationToken.None);

        metrics.ReadinessHealthy.Should().BeTrue();
        metrics.MigrationFailed.Should().BeNull();
        metrics.AlertDeliveryDegraded.Should().BeNull();
        metrics.AlertDeliveryFailedCount.Should().BeNull();
        metrics.FailedJobsCount.Should().BeNull();
        metrics.QueueBacklogDepth.Should().BeNull();
        metrics.SelfCheckFailures.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task SampleReadyAsync_AllSubsystemsHealthy_ReportsZeroFailuresAndHealthyFlags()
    {
        var now = new DateTimeOffset(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);
        await using var provider = await BuildHealthyProviderAsync(now);
        var sampler = new OpsHeartbeatHealthMetricsSampler(
            provider,
            new FixedTimeProvider(now),
            NullLogger<OpsHeartbeatHealthMetricsSampler>.Instance);

        var metrics = await sampler.SampleReadyAsync(CancellationToken.None);

        metrics.ReadinessHealthy.Should().BeTrue();
        metrics.MigrationFailed.Should().BeFalse();
        metrics.AlertDeliveryDegraded.Should().BeFalse();
        metrics.AlertDeliveryFailedCount.Should().Be(0);
        metrics.FailedJobsCount.Should().Be(0);
        metrics.QueueBacklogDepth.Should().Be(0);
        metrics.SelfCheckFailures.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task SampleReadyAsync_AlertObservationMissing_ReportsNull()
    {
        var alertHealth = Substitute.For<IAlertDispatchHealth>();
        alertHealth.IsDispatcherEnabled.Returns(true);
        alertHealth.IsDispatcherRunning.Returns(true);
        alertHealth.IsStoragePollFailing.Returns(false);
        alertHealth.LastObservation.Returns((AlertDispatchObservation?)null);

        var services = new ServiceCollection();
        services.AddSingleton(alertHealth);
        await using var provider = services.BuildServiceProvider();
        var sampler = new OpsHeartbeatHealthMetricsSampler(
            provider,
            TimeProvider.System,
            NullLogger<OpsHeartbeatHealthMetricsSampler>.Instance);

        var metrics = await sampler.SampleReadyAsync(CancellationToken.None);

        metrics.AlertDeliveryDegraded.Should().BeNull();
        metrics.AlertDeliveryFailedCount.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task SampleReadyAsync_AlertObservationMissingWithPollFailing_ReportsDegraded()
    {
        var alertHealth = Substitute.For<IAlertDispatchHealth>();
        alertHealth.IsDispatcherEnabled.Returns(true);
        alertHealth.IsDispatcherRunning.Returns(true);
        alertHealth.IsStoragePollFailing.Returns(true);
        alertHealth.LastObservation.Returns((AlertDispatchObservation?)null);

        var services = new ServiceCollection();
        services.AddSingleton(alertHealth);
        await using var provider = services.BuildServiceProvider();
        var sampler = new OpsHeartbeatHealthMetricsSampler(
            provider,
            TimeProvider.System,
            NullLogger<OpsHeartbeatHealthMetricsSampler>.Instance);

        var metrics = await sampler.SampleReadyAsync(CancellationToken.None);

        metrics.AlertDeliveryDegraded.Should().BeTrue();
        metrics.AlertDeliveryFailedCount.Should().BeNull();
    }

    private static async Task<ServiceProvider> BuildHealthyProviderAsync(DateTimeOffset now)
    {
        var migrationState = new MigrationState();
        var alertHealth = Substitute.For<IAlertDispatchHealth>();
        alertHealth.IsDispatcherEnabled.Returns(true);
        alertHealth.IsDispatcherRunning.Returns(true);
        alertHealth.IsStoragePollFailing.Returns(false);
        alertHealth.LastObservation.Returns(new AlertDispatchObservation(
            new AlertDispatchBacklog { PendingCount = 0, DeadLetteredCount = 0 },
            now));

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(null, null, Arg.Any<CancellationToken>()).Returns([]);
        jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [] });

        var selfCheckSource = Substitute.For<IOpsSelfCheckSource>();
        selfCheckSource.CurrentVersion.Returns("1.0.0");
        var selfChecks = new OpsSelfChecks(new FixedTimeProvider(now), selfCheckSource);
        await selfChecks.EvaluateAsync(CancellationToken.None);

        var services = new ServiceCollection();
        services.AddSingleton(migrationState);
        services.AddSingleton(alertHealth);
        services.AddSingleton(jobStore);
        services.AddSingleton(selfChecks);
        services.AddSingleton<IOptionsMonitor<OpsFindingsOptions>>(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()));
        return services.BuildServiceProvider();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task SampleReadyAsync_SlowJobStoreTimesOut_OmitsOnlyJobMetrics()
    {
        var migrationState = new MigrationState();
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(null, null, Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), callInfo.Arg<CancellationToken>());
                return [];
            });

        var services = new ServiceCollection();
        services.AddSingleton(migrationState);
        services.AddSingleton(jobStore);
        await using var provider = services.BuildServiceProvider();
        var sampler = new OpsHeartbeatHealthMetricsSampler(
            provider,
            TimeProvider.System,
            NullLogger<OpsHeartbeatHealthMetricsSampler>.Instance)
        {
            JobStoreSampleTimeout = TimeSpan.FromMilliseconds(50),
        };

        var metrics = await sampler.SampleReadyAsync(CancellationToken.None);

        metrics.ReadinessHealthy.Should().BeTrue();
        metrics.MigrationFailed.Should().BeFalse();
        metrics.FailedJobsCount.Should().BeNull();
        metrics.QueueBacklogDepth.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coordinator_WithSamplerAndNotReadyHost_PublishesHealthMetricsAndReleasesOnFailure()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var publisher = Substitute.For<IOpsHeartbeatPublisher>();
        OpsHeartbeatHealthMetrics? captured = null;
        publisher.PublishAsync("honua-stack", Arg.Do<OpsHeartbeatHealthMetrics>(m => captured = m), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await using var provider = BuildNotReadyCoordinatorProvider();
        var coordinator = new OpsHeartbeatCoordinator(jobStore, publisher, provider.GetRequiredService<IServiceScopeFactory>());

        await coordinator.PublishAsync("honua-stack", CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.ReadinessHealthy.Should().BeFalse();
        captured.MigrationFailed.Should().BeTrue();

        publisher.PublishAsync("honua-stack", Arg.Any<OpsHeartbeatHealthMetrics>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("CloudWatch down")));
        var act = () => coordinator.PublishAsync("honua-stack", CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
        await jobStore.Received(1).ReleaseLeaseAsync("ops-heartbeat:honua-stack:not-ready", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(Timeout.Infinite)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coordinator_DatabaseUnavailable_ReportsNotReadyInEveryAlarmPeriod(int readinessDelayMilliseconds)
    {
        var clock = new SteppingTimeProvider();
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryAcquireLeaseAsync(default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromException<bool>(new NpgsqlException("connection refused")));
        var publisher = Substitute.For<IOpsHeartbeatPublisher>();
        var reports = new List<OpsHeartbeatHealthMetrics>();
        publisher.PublishAsync("honua-stack", Arg.Do<OpsHeartbeatHealthMetrics>(reports.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var replica = new OpsHeartbeatReplica(jobStore, publisher, clock)
        {
            IsReady = false,
            ReadinessDelay = TimeSpan.FromMilliseconds(readinessDelayMilliseconds),
        };

        await replica.PublishAsync("honua-stack");
        await replica.PublishAsync("honua-stack");
        reports.Should().ContainSingle().Which.ReadinessHealthy.Should().BeFalse();
        clock.Now += OpsHeartbeatCoordinator.OwnReportInterval;
        await replica.PublishAsync("honua-stack");

        reports.Should().HaveCount(2).And.OnlyContain(report => report.ReadinessHealthy == false);
        await publisher.DidNotReceive().PublishAsync("honua-stack", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coordinator_NotReadyTaskBesideReadyOne_ReportsTaskNotReadyAfterThresholdWithoutReadinessAlarm()
    {
        var clock = new SteppingTimeProvider();
        var publisher = Substitute.For<IOpsHeartbeatPublisher>();
        var reports = new List<OpsHeartbeatHealthMetrics>();
        publisher.PublishAsync("honua-stack", Arg.Do<OpsHeartbeatHealthMetrics>(reports.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var replica = new OpsHeartbeatReplica(Substitute.For<IExecutionJobStore>(), publisher, clock) { IsReady = false };

        await replica.PublishAsync("honua-stack");
        reports.Should().ContainSingle();
        reports[0].TaskNotReady.Should().BeNull();
        reports[0].ReadinessHealthy.Should().BeNull();

        clock.Now += OpsHeartbeatCoordinator.SustainedNotReadyThreshold;
        await replica.PublishAsync("honua-stack");

        reports.Should().HaveCount(2);
        reports[1].TaskNotReady.Should().BeTrue();
        reports[1].ReadinessHealthy.Should().BeNull();
        reports[1].MigrationFailed.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coordinator_NotReadyTaskRecoversBeforeThreshold_ResetsSustainedTimer()
    {
        var clock = new SteppingTimeProvider();
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);
        var publisher = Substitute.For<IOpsHeartbeatPublisher>();
        var reports = new List<OpsHeartbeatHealthMetrics>();
        publisher.PublishAsync("honua-stack", Arg.Do<OpsHeartbeatHealthMetrics>(reports.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var replica = new OpsHeartbeatReplica(jobStore, publisher, clock) { IsReady = false };

        await replica.PublishAsync("honua-stack");
        clock.Now += OpsHeartbeatCoordinator.SustainedNotReadyThreshold - TimeSpan.FromSeconds(10);
        replica.IsReady = true;
        await replica.PublishAsync("honua-stack");
        replica.IsReady = false;
        clock.Now += OpsHeartbeatCoordinator.OwnReportInterval;
        await replica.PublishAsync("honua-stack");

        reports.Should().HaveCount(2);
        reports.Should().OnlyContain(report => report.TaskNotReady == null && report.ReadinessHealthy == null);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coordinator_FailedMigrationBesideAnotherReporter_IsReportedInEveryAlarmPeriod()
    {
        var clock = new SteppingTimeProvider();
        var publisher = Substitute.For<IOpsHeartbeatPublisher>();
        await using var replica = new OpsHeartbeatReplica(Substitute.For<IExecutionJobStore>(), publisher, clock) { IsReady = false };
        replica.Migrations.MarkFailed("schema");

        await replica.PublishAsync("honua-stack");
        clock.Now += TimeSpan.FromSeconds(30);
        await replica.PublishAsync("honua-stack");

        await publisher.Received(2).PublishAsync(
            "honua-stack", Arg.Is<OpsHeartbeatHealthMetrics>(report => report.MigrationFailed == true), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coordinator_DatabaseLostAfterTakingTheTurn_GivesTheTurnBack()
    {
        const string turn = "ops-heartbeat:honua-stack:not-ready";
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryAcquireLeaseAsync(turn, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        jobStore.TryAcquireLeaseAsync("ops-heartbeat:honua-stack:ready-task", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new NpgsqlException("connection reset")));
        var publisher = Substitute.For<IOpsHeartbeatPublisher>();
        await using var replica = new OpsHeartbeatReplica(jobStore, publisher) { IsReady = false };

        await replica.PublishAsync("honua-stack");

        await jobStore.Received(1).ReleaseLeaseAsync(turn, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await publisher.Received(1).PublishAsync(
            "honua-stack", Arg.Is<OpsHeartbeatHealthMetrics>(report => report.ReadinessHealthy == false), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Coordinator_WithoutSampler_PublishesLegacyHeartbeatOnly()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var publisher = Substitute.For<IOpsHeartbeatPublisher>();
        publisher.PublishAsync("honua-stack", Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var services = new ServiceCollection();
        await using var provider = services.BuildServiceProvider();
        var coordinator = new OpsHeartbeatCoordinator(jobStore, publisher, provider.GetRequiredService<IServiceScopeFactory>());

        await coordinator.PublishAsync("honua-stack", CancellationToken.None);

        await publisher.Received(1).PublishAsync("honua-stack", Arg.Any<CancellationToken>());
        await publisher.DidNotReceiveWithAnyArgs().PublishAsync(default!, default!, default);
    }

    private static async Task<ServiceProvider> BuildDegradedProviderAsync(DateTimeOffset now)
    {
        var migrationState = new MigrationState();
        migrationState.MarkFailed("migration 290 failed");

        var alertHealth = Substitute.For<IAlertDispatchHealth>();
        alertHealth.IsDispatcherEnabled.Returns(true);
        alertHealth.IsDispatcherRunning.Returns(true);
        alertHealth.IsStoragePollFailing.Returns(false);
        alertHealth.LastObservation.Returns(new AlertDispatchObservation(
            new AlertDispatchBacklog { PendingCount = 12, DeadLetteredCount = 3 },
            now));

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(null, null, Arg.Any<CancellationToken>())
            .Returns([CreateJob("j1", ExecutionJobStatus.Queued, now), CreateJob("j2", ExecutionJobStatus.Running, now)]);
        jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items = [CreateJob("f1", ExecutionJobStatus.Failed, now.AddMinutes(-10))],
            });

        var selfCheckSource = Substitute.For<IOpsSelfCheckSource>();
        selfCheckSource.CurrentVersion.Returns("1.0.0");
        selfCheckSource.ReadIdentityProvidersAsync(Arg.Any<CancellationToken>())
            .Returns([new OpsIdentityProviderHealth(Guid.NewGuid(), IsReachable: false)]);
        selfCheckSource.ReadLatestReleaseAsync(Arg.Any<CancellationToken>())
            .Returns(new OpsPublishedRelease("9.9.9", new Uri("https://example.invalid/notes")));
        var selfChecks = new OpsSelfChecks(new FixedTimeProvider(now), selfCheckSource);
        await selfChecks.EvaluateAsync(CancellationToken.None);

        var services = new ServiceCollection();
        services.AddSingleton(migrationState);
        services.AddSingleton(alertHealth);
        services.AddSingleton(jobStore);
        services.AddSingleton(selfChecks);
        services.AddSingleton<IOptionsMonitor<OpsFindingsOptions>>(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()));
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildNotReadyCoordinatorProvider()
    {
        var readiness = Substitute.For<IReadinessCheckService>();
        readiness.CheckReadinessAsync(Arg.Any<CancellationToken>())
            .Returns(ReadinessResult.NotReady("migration failed", ReadinessReasonCodes.MigrationsInProgress));
        var migrationState = new MigrationState();
        migrationState.MarkFailed("boom");

        var services = new ServiceCollection();
        services.AddScoped(_ => readiness);
        services.AddSingleton(migrationState);
        services.AddSingleton<OpsHeartbeatHealthMetricsSampler>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ILogger<OpsHeartbeatHealthMetricsSampler>>(NullLogger<OpsHeartbeatHealthMetricsSampler>.Instance);
        return services.BuildServiceProvider();
    }

    private static ExecutionJobRecord CreateJob(string id, ExecutionJobStatus status, DateTimeOffset timestamp) => new()
    {
        OperationId = id,
        Status = status,
        CreatedAt = timestamp,
        UpdatedAt = timestamp,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = "test-workload",
        },
    };

    private sealed class SteppingTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
