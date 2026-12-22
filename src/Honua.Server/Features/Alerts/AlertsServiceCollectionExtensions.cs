// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Alerts;
using Honua.Server.Startup;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal static class AlertsServiceCollectionExtensions
{
    public static IServiceCollection AddAlerts(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<AlertOptions>()
            .Bind(configuration.GetSection(AlertOptions.SectionName))
            // These workers use instance-wide persistence, outside the HTTP tenant
            // middleware. Admin route denial cannot isolate evaluation or delivery.
            .Validate(options => !options.Enabled || IsSingleTenant(configuration),
                "Alert processing cannot run with tenant resolution or schema routing enabled: " +
                "alert evaluation and delivery stores are instance-wide. Set Alerts:Enabled=false " +
                "on multi-tenant instances; use a separate single-tenant instance for Preview alerts.")
            // Ops notices share the same instance-wide outbox and dispatcher, which now runs for them.
            .Validate(options => !options.Ops.Enabled || IsSingleTenant(configuration),
                "Ops notification delivery cannot run with tenant resolution or schema routing enabled: " +
                "the alert outbox and dispatcher are instance-wide. Set Alerts:Ops:Enabled=false on multi-tenant instances.")
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<AlertOptions>, AlertOptionsValidator>();
        services.AddSingleton<IValidateOptions<AlertOptions>, Honua.Alerts.Ops.OpsConsoleAddressValidator>();
        services
            .AddOptions<AlertDeliveryOptions>()
            .Bind(configuration.GetSection(AlertDeliveryOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<AlertDeliveryOptions>, AlertDeliveryOptionsValidator>();

        // alerts.geofence is Preview and must be an explicit opt-in. Keep both workers
        // dormant when the capability flag is absent so the manifest cannot claim the
        // feature is disabled while it still evaluates rules or delivers notifications.
        // Alerts:Ops is separate: the dispatcher still delivers ops-source notices to the operator.
        var experimentalFlags = new CapabilityFlagOptions();
        CapabilityFlagOptions.Bind(
            experimentalFlags,
            configuration.GetSection(CapabilityFlagOptions.SectionName));
        if (!experimentalFlags.IsExperimentalEnabled("alerts.geofence"))
        {
            services.PostConfigure<AlertOptions>(options => options.Enabled = false);
        }

        // Alert-pipeline OTel metrics: a singleton that owns its instruments on the shared
        // "Honua" meter (created via IMeterFactory), injected into the writer, dispatcher, and
        // ops-notification composition instead of a process-global static.
        services.AddSingleton<AlertPipelineMetrics>();
        services.AddScoped<AlertDispatchWriter>();
        services.AddScoped<IAlertPipeline, AlertPipeline>();
        services.AddScoped<IAlertEvaluator, DefaultAlertEvaluator>();
        services.AddScoped<IAlertEditionPolicy, AlertEditionPolicy>();

        // Per-channel outbound notification rate cap (shared by the dispatcher across passes).
        services.AddScoped<AlertNotificationRateLimiter>();

        // Per-channel delivery circuit breaker (shared by the dispatcher and ops-notification
        // composition) so a persistently-failing channel produces bounded dead-letter volume.
        services.AddScoped<AlertChannelCircuitBreaker>();

        // Second outbox consumer: ops notifications (deploy/job terminal events).
        services.AddScoped<Honua.Alerts.Ops.OpsNotificationService>();
        services.TryAddSingleton<IOpsNoticeSink, Honua.Alerts.Ops.OpsNoticeSink>();
        services.AddScoped<Honua.Alerts.Ops.AiMonthlyActorNoticePublisher>();
        services.AddScoped<Honua.Alerts.Ops.AiIncidentNoticePublisher>();
        services.AddSingleton<Honua.Alerts.Ops.AiMonthlyActorNoticeReconciler>();
        services.AddSingleton<ILeaderElectionStrategy>(serviceProvider => new LeaseLeaderElectionStrategy(
            serviceProvider.SharedLeaseStore(),
            serviceProvider.GetRequiredService<IOptions<AlertOptions>>(),
            serviceProvider.GetRequiredService<ILogger<LeaseLeaderElectionStrategy>>()));
        services.AddSingleton<RealtimeAlertNotificationBroadcaster>();
        services.AddAlertDeliveryChannels(configuration);

        // Register the evaluator once and expose it both as the hosted service and as the
        // evaluation health-state source (heartbeat / no-leader), so the evaluation health check
        // and the readiness path read the live snapshot.
        services.AddSingleton<AlertEvaluationBackgroundService>();
        services.AddSingleton<IAlertEvaluationHealth>(sp => sp.GetRequiredService<AlertEvaluationBackgroundService>());

        // Register the dispatcher once and expose it both as the hosted service and as the
        // health-state source, so the dispatch-backlog health check reads the live snapshot.
        RegisterAlertDispatcher(services);
        // Evaluation, dispatch, and the audit reconciler are polling loops that each take a
        // pooled connection. An event-handler Lambda cannot spare them from its pool of 2.
        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            services.AddHostedService(sp => sp.GetRequiredService<AlertEvaluationBackgroundService>());
            services.AddHostedService(sp => sp.GetRequiredService<AlertDispatchBackgroundService>());
        }

        // Alert domain audit outbox. Registered unconditionally: the operator
        // lifecycle endpoints are mapped regardless of the geofence capability flag,
        // and an unreconciled audit intent is a control-plane integrity gap whether or
        // not the evaluation pipeline is running.
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<AlertAuditOutboxCompleter>();
        services.AddScoped<IAlertAuditCompleter>(sp => sp.GetRequiredService<AlertAuditOutboxCompleter>());
        services.AddSingleton<AlertAuditOutboxReconciler>();
        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            services.AddHostedService(sp => sp.GetRequiredService<AlertAuditOutboxReconciler>());
            services.AddHostedService(sp => sp.GetRequiredService<Honua.Alerts.Ops.AiMonthlyActorNoticeReconciler>());
        }

        return services;
    }

    private static void RegisterAlertDispatcher(IServiceCollection services)
    {
        services.TryAddSingleton<AlertDeliveryHealthTracker>();
        services.TryAddSingleton<IAlertDeliveryHealthTracker>(sp => sp.GetRequiredService<AlertDeliveryHealthTracker>());
        services.AddSingleton<AlertDispatchBackgroundService>(sp => new AlertDispatchBackgroundService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetServices<IAlertDeliverySink>(),
            sp.GetRequiredService<IOptions<AlertOptions>>(),
            sp.GetRequiredService<AlertPipelineMetrics>(),
            sp.GetRequiredService<ILogger<AlertDispatchBackgroundService>>(),
            sp.GetService<TimeProvider>())
        {
            DeliveryHealth = sp.GetRequiredService<IAlertDeliveryHealthTracker>(),
        });
        services.AddSingleton<IAlertDispatchHealth>(sp => sp.GetRequiredService<AlertDispatchBackgroundService>());
    }

    private static bool IsSingleTenant(IConfiguration configuration)
        => !configuration.GetValue("MultiTenancy:Enabled", new TenantContextOptions().Enabled)
            && !configuration.GetValue<bool>("MultiTenancy:SchemaRouting:Enabled");
}
