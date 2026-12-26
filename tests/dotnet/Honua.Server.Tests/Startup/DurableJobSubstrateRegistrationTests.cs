// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Geoprocessing;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Startup;

// The job store, queue, log store and result packages live in the system database, so a host
// composes them from its NpgsqlDataSource and from nothing else.
public sealed class DurableJobSubstrateRegistrationTests
{
    private static readonly Type[] _jobSubstrateServices =
    [
        typeof(IExecutionJobStore),
        typeof(IJobStoreClock),
        typeof(IReconcilableJobSource),
        typeof(IJobQueue),
        typeof(IQueueClaimReconciler),
        typeof(IExecutionLogStore),
        typeof(IGeoprocessingResultPackageStore),
    ];

    [UnitTest]
    public void ServingHost_WithSystemDatabaseAndNoRedis_ResolvesTheJobSubstrateFromPostgres()
    {
        var services = ComposeServingHost(withSystemDatabase: true);
        using var provider = BuildProvider(services);

        AssertStoreClockAndCandidateSourceAreTheJobStore(provider);
        var queue = provider.GetRequiredService<IJobQueue>().Should().BeOfType<PostgresJobQueue>().Subject;
        provider.GetRequiredService<IQueueClaimReconciler>().Should().BeSameAs(queue);
        provider.GetRequiredService<IExecutionLogStore>().Should().BeOfType<PostgresExecutionLogStore>();
        provider.GetRequiredService<IGeoprocessingResultPackageStore>()
            .Should().BeOfType<PostgresGeoprocessingResultPackageStore>();
        HostedImplementations(services).Should().Contain(typeof(JobExecutionService));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(JobReconciliationService));
        provider.GetRequiredService<PollWakeSignal<IJobQueue>>()
            .Should().BeSameAs(provider.GetRequiredService<PollWakeSignal<IJobQueue>>(), "the queue and its claim loop share one signal")
            .And.NotBeSameAs(provider.GetRequiredService<PollWakeSignal<IExecutionJobStore>>());
    }

    [UnitTest]
    public void ServingHost_WithoutSystemDatabase_RegistersNoJobSubstrate()
    {
        var services = ComposeServingHost(withSystemDatabase: false);

        foreach (var service in _jobSubstrateServices)
        {
            services.Should().NotContain(
                descriptor => descriptor.ServiceType == service,
                $"{service.Name} needs the system database");
        }

        HostedImplementations(services).Should().NotContain(typeof(JobExecutionService));
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(JobReconciliationService));
    }

    // AssignedExecutionJobQueue takes the store clock as an optional argument and reads the node
    // clock without it, so a worker that lost the registration would still start.
    [UnitTest]
    public void ExecutionWorker_AfterTheWorkerProfile_KeepsTheStoreClockAndClaimsOnlyItsOperation()
    {
        var services = ComposeServingHost(withSystemDatabase: true);

        services.ApplyExecutionWorkerProfile(new ExecutionWorkerLaunch { OperationId = "gp-assigned" });

        using var provider = BuildProvider(services);
        AssertStoreClockAndCandidateSourceAreTheJobStore(provider);
        provider.GetRequiredService<IJobQueue>().Should().BeOfType<AssignedExecutionJobQueue>();
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(PostgresJobQueue));
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IQueueClaimReconciler));
    }

    [UnitTest]
    public void ExecutionJobReconciliation_OnAHostWithTheJobStore_RegistersTheReconcilerAndBackstopSweep()
    {
        var services = ComposeServingHost(withSystemDatabase: true);

        services.AddExecutionJobReconciliation();
        services.AddExecutionJobReconciliationLoops(new ConfigurationBuilder().Build());

        services.AddSingleton(Substitute.For<IUniversalProgressStore>());
        using var provider = BuildProvider(services);
        provider.GetRequiredService<IExecutionJobReconciler>()
            .Should().BeOfType<ExecutionJobReconciler>()
            .Which.LogStore.Should().BeOfType<PostgresExecutionLogStore>();
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(ExecutionJobBackstopSweepService));
        HostedImplementations(services).Should().Contain(
        [
            typeof(ExecutionJobReconcilerBackgroundService),
            typeof(ExecutionJobBackstopSweepService),
            typeof(ExecutionQueueDepthCollectorBackgroundService),
            typeof(JobStoreRetentionSweepService),
        ]);
    }

    [UnitTest]
    public void ExecutionJobReconciliation_OnAHostWithTheJobStore_RegistersTheRetentionSweepAsAScheduledTick()
    {
        var services = ComposeServingHost(withSystemDatabase: true);

        services.AddExecutionJobReconciliation();
        using var provider = BuildProvider(services);

        services.Should().ContainSingle(descriptor =>
            descriptor.ServiceType == typeof(IScheduledTickHandler)
            && descriptor.ImplementationType == typeof(JobStoreRetentionScheduledTickHandler));
        ActivatorUtilities.CreateInstance<JobStoreRetentionScheduledTickHandler>(provider)
            .Kind.Should().Be(ScheduledTickKind.JobStoreRetention);
    }

    // JobReconciliationService, ExecutionJobReconciler and ExecutionJobReconcilerBackgroundService
    // take the store clock and the candidate source as optional arguments and fall back to the node
    // clock and a scan of every active job, so nothing fails at startup when a registration is lost.
    private static void AssertStoreClockAndCandidateSourceAreTheJobStore(IServiceProvider provider)
    {
        var store = provider.GetRequiredService<IExecutionJobStore>().Should().BeOfType<PostgresExecutionJobStore>().Subject;
        provider.GetService<IJobStoreClock>().Should().BeSameAs(
            store, "expiry is judged on the database clock, never on a node's");
        provider.GetService<IReconcilableJobSource>().Should().BeSameAs(
            store, "reconciliation reads its candidates from the store's index");
    }

    // Composes the job substrate in the order the serving composition root does. Nothing connects
    // to the database: no statement runs.
    private static ServiceCollection ComposeServingHost(bool withSystemDatabase)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (withSystemDatabase)
        {
            services.AddSingleton(_ => NpgsqlDataSource.Create("Host=localhost;Database=unused"));
        }

        var configuration = new ConfigurationBuilder().Build();
        services.AddGeoprocessing(configuration);
        services.AddJobOrchestration();
        services.AddJobWorker(configuration);
        return services;
    }

    private static Type[] HostedImplementations(IServiceCollection services)
        => services
            .Where(static descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType is not null)
            .Select(static descriptor => descriptor.ImplementationType!)
            .ToArray();

    // Not ValidateOnBuild: AddGeoprocessing contributes descriptors that need the rest of the
    // server composition, which these tests do not stand up.
    private static ServiceProvider BuildProvider(IServiceCollection services)
        => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
}
