// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Migration.Watermark;
using Honua.Core.Features.Orchestration.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Features.Orchestration;

internal static class OrchestrationServiceCollectionExtensions
{
    public static IServiceCollection AddOrchestration(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);

        // The workflow stores live in the system database. A host without one (the DuckDB or
        // MySQL data source) registers no engine, so the background services stay off, admin
        // cancel returns its documented 503 and schedule publishing returns the
        // workflow-definition-store capability refusal.
        if (!services.HasSystemDataSource())
        {
            return services;
        }

        services.TryAddSingleton<PostgresWorkflowDefinitionStore>();
        services.TryAddSingleton<IWorkflowDefinitionStore>(sp => sp.GetRequiredService<PostgresWorkflowDefinitionStore>());
        services.TryAddSingleton(typeof(PollWakeSignal<>));
        services.TryAddSingleton<PostgresWorkflowRunStore>();
        services.TryAddSingleton<IWorkflowRunStore>(sp => sp.GetRequiredService<PostgresWorkflowRunStore>());

        services.TryAddSingleton<WorkflowOrchestrationEngine>();
        services.TryAddSingleton<IWorkflowCancellationCoordinator>(sp =>
            sp.GetRequiredService<WorkflowOrchestrationEngine>());

        // Durable per-pipeline+source high-water marks for incremental ("changed-since") extract.
        services.TryAddSingleton<ISourceWatermarkStore, PostgresSourceWatermarkStore>();

        // Event/CDC trigger probes. The change-feed probe adapts the scoped IChangeTracker; the
        // object-store probe is a poll-based file-system baseline whose StoreId->root bindings come
        // from configuration (Orchestration:ObjectStoreTriggers:Roots:<storeId> = <path>). Bindings
        // are read manually (no reflection binder) to stay AOT-safe.
        services.TryAddSingleton<IChangeFeedGenerationProbe, ChangeTrackerGenerationProbe>();
        services.TryAddSingleton<IObjectStoreTriggerProbe>(sp =>
            new FileSystemObjectStoreTriggerProbe(
                ReadObjectStoreRoots(sp.GetService<IConfiguration>())));

        return services;
    }

    private static Dictionary<string, string> ReadObjectStoreRoots(IConfiguration? configuration)
    {
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        var section = configuration?.GetSection("Orchestration:ObjectStoreTriggers:Roots");
        if (section is null || !section.Exists())
        {
            return roots;
        }

        foreach (var child in section.GetChildren()
                     .Where(child => !string.IsNullOrWhiteSpace(child.Key) && !string.IsNullOrWhiteSpace(child.Value)))
        {
            roots[child.Key] = child.Value!;
        }

        return roots;
    }

    public static IServiceCollection AddOrchestrationBackgroundServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!services.Any(d => d.ServiceType == typeof(WorkflowOrchestrationEngine)))
        {
            return services;
        }

        services.AddHostedService<WorkflowOrchestrationBackgroundService>();

        // Cron scheduler tick: a single shared singleton instance so the in-memory compiled-cron
        // cache survives across ticks whether the in-process timer or the scheduled-tick dispatcher
        // drives it. The IScheduledTickHandler is registered in BOTH trigger modes so EventBridge
        // Scheduler can drive the tick under TriggerMode=Event; the in-process timer is hosted only
        // under TriggerMode=Poll (default, on-prem), keeping that path byte-for-byte unchanged.
        services.TryAddSingleton(CreateScheduler);
        services.AddSingleton<IScheduledTickHandler, WorkflowSchedulerScheduledTickHandler>();
        if (ControlPlaneTriggerModeResolver.ShouldHostInProcessTimers(configuration))
        {
            services.AddHostedService(sp => sp.GetRequiredService<WorkflowSchedulerBackgroundService>());
        }

        // Event/CDC trigger reconciler (object-store + change-feed probes). The change-feed
        // probe reads Postgres. An event-handler Lambda must not keep that poller: it would
        // resume on the next thaw and hold a connection after the invocation releases the pool.
        // The scheduled-tick handler above still runs the cron tick when EventBridge asks.
        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            services.AddHostedService<WorkflowEventTriggerBackgroundService>();
        }

        return services;
    }

    private static WorkflowSchedulerBackgroundService CreateScheduler(IServiceProvider services)
        => new(
            services.GetRequiredService<IWorkflowDefinitionStore>(),
            services.GetRequiredService<WorkflowOrchestrationEngine>(),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<WorkflowSchedulerBackgroundService>>())
        {
            Notices = services.GetService<IOpsNoticeSink>()
        };
}
