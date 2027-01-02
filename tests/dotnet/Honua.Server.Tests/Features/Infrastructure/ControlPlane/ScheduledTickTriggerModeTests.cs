// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.FileStorage;
using Honua.Geoprocessing;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Orchestration;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.Infrastructure)]
public sealed class ScheduledTickTriggerModeTests
{
    private static readonly (Type TimerType, Type HandlerType)[] ProductionScheduledTickPairs =
    [
        (typeof(WorkflowSchedulerBackgroundService), typeof(WorkflowSchedulerScheduledTickHandler)),
        (typeof(DigestFlushBackgroundService), typeof(DigestFlushScheduledTickHandler)),
        (typeof(JobReconciliationService), typeof(JobReconciliationScheduledTickHandler)),
        (typeof(FileStorageCleanupService), typeof(FileStorageCleanupScheduledTickHandler)),
        (typeof(WorkspaceCleanupService), typeof(WorkspaceCleanupScheduledTickHandler)),
        (typeof(GeoprocessingOutputArtifactSweeper), typeof(GeoprocessingOutputArtifactSweeperScheduledTickHandler)),
        (typeof(TileCacheExpiryHostedService), typeof(TileCacheExpiryScheduledTickHandler)),
    ];

    private static IConfiguration Configuration(string? triggerMode)
    {
        var values = new Dictionary<string, string?>
        {
            ["FileStorage:Provider"] = "Local",
            ["FileStorage:EnableAutomaticCleanup"] = "true",
        };
        if (triggerMode is not null)
        {
            values["ControlPlane:TriggerMode"] = triggerMode;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Resolver_Unconfigured_DefaultsToPoll_HostsInProcessTimers()
    {
        var configuration = Configuration(triggerMode: null);

        ControlPlaneTriggerModeResolver.IsEventMode(configuration).Should().BeFalse();
        ControlPlaneTriggerModeResolver.ShouldHostInProcessTimers(configuration).Should().BeTrue();
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData("Poll")]
    [InlineData("poll")]
    [InlineData("not-a-mode")]
    public void Resolver_NonEvent_HostsInProcessTimers(string mode)
    {
        var configuration = Configuration(mode);

        ControlPlaneTriggerModeResolver.IsEventMode(configuration).Should().BeFalse();
        ControlPlaneTriggerModeResolver.ShouldHostInProcessTimers(configuration).Should().BeTrue();
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData("Event")]
    [InlineData("event")]
    [InlineData("EVENT")]
    public void Resolver_Event_DoesNotHostInProcessTimers(string mode)
    {
        var configuration = Configuration(mode);

        ControlPlaneTriggerModeResolver.IsEventMode(configuration).Should().BeTrue();
        ControlPlaneTriggerModeResolver.ShouldHostInProcessTimers(configuration).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ProductionRegistrations_PollMode_HostsTimersAndRegistersHandlers()
    {
        var services = ComposeProductionScheduledTickSites(Configuration("Poll"));

        foreach (var (timerType, handlerType) in ProductionScheduledTickPairs)
        {
            HostsTimer(services, timerType).Should().BeTrue(
                $"Poll mode must host in-process timer {timerType.Name}");
            HasTickHandler(services, handlerType).Should().BeTrue(
                $"Poll mode must register scheduled-tick handler {handlerType.Name}");
        }
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ProductionRegistrations_EventMode_OmitsTimersAndKeepsHandlers()
    {
        var services = ComposeProductionScheduledTickSites(Configuration("Event"));

        foreach (var (timerType, handlerType) in ProductionScheduledTickPairs)
        {
            HostsTimer(services, timerType).Should().BeFalse(
                $"Event mode must not host in-process timer {timerType.Name}");
            HasTickHandler(services, handlerType).Should().BeTrue(
                $"Event mode must keep scheduled-tick handler {handlerType.Name}");
        }
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public void ProgramHost_PollMode_HostsTemporaryFileCleanupTimerAndRegistersHandler()
    {
        using var factory = CreateProgramHost("Poll");

        factory.Services.GetServices<IHostedService>()
            .OfType<TemporaryFileCleanupService>()
            .Should().ContainSingle();
        factory.Services.GetServices<IScheduledTickHandler>()
            .OfType<TemporaryFileCleanupScheduledTickHandler>()
            .Should().ContainSingle();
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public void ProgramHost_EventMode_OmitsTemporaryFileCleanupTimerAndKeepsHandler()
    {
        using var factory = CreateProgramHost("Event");

        factory.Services.GetServices<IHostedService>()
            .OfType<TemporaryFileCleanupService>()
            .Should().BeEmpty();
        factory.Services.GetServices<IScheduledTickHandler>()
            .OfType<TemporaryFileCleanupScheduledTickHandler>()
            .Should().ContainSingle();
    }

    private static WebApplicationFactory<Program> CreateProgramHost(string triggerMode)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ControlPlane:TriggerMode"] = triggerMode,
        };
        return ConfiguredWebApplicationFactory.Create(
            builder =>
            {
                TestWebApplicationFactory.ConfigureForTests(builder);
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            },
            bootstrapSettings: settings);
    }

    private static ServiceCollection ComposeProductionScheduledTickSites(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton<WorkflowOrchestrationEngine>(_ => throw new InvalidOperationException("not resolved"));
        services.AddSingleton<IJobQueue>(_ => throw new InvalidOperationException("not resolved"));
        services.AddSingleton<IWorkspaceStore>(_ => throw new InvalidOperationException("not resolved"));
        services.AddSingleton<IArtifactStore>(_ => throw new InvalidOperationException("not resolved"));
        services.AddSingleton<IGeoprocessingOutputObjectStore>(_ => throw new InvalidOperationException("not resolved"));
        services.AddSingleton<IExecutionJobStore>(_ => throw new InvalidOperationException("not resolved"));

        services.AddOrchestrationBackgroundServices(configuration);
        services.AddAlertDeliveryChannels(configuration);
        services.AddJobWorker(configuration);
        services.AddCloudFileStorage(configuration);
        services.AddGeoprocessing(configuration);
        services.AddHonuaImportExportAndTileOperations(configuration);
        return services;
    }

    private static bool HostsTimer(IServiceCollection services, Type timerType)
        => services.Any(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && (descriptor.ImplementationType == timerType
                || descriptor.ImplementationFactory?.Method.ReturnType == timerType));

    private static bool HasTickHandler(IServiceCollection services, Type handlerType)
        => services.Any(descriptor =>
            descriptor.ServiceType == typeof(IScheduledTickHandler)
            && (descriptor.ImplementationType == handlerType
                || descriptor.ImplementationFactory?.Method.ReturnType == handlerType));
}
