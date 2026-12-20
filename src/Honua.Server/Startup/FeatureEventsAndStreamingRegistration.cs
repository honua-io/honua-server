// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Events.Outbox;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Extensions;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming.Conformance;
using Honua.Server.Features.Streaming;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Startup;

// Feature-change events are read from the PostgreSQL change log (ADR-0085); streams follow it through the realtime fan-out provider.
internal static class FeatureEventsAndStreamingRegistration
{
    public static IServiceCollection AddHonuaFeatureEventsAndStreaming(
        this IServiceCollection services,
        IConfiguration configuration,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        services.Configure<FeatureChangeEventOptions>(
            configuration.GetSection(FeatureChangeEventOptions.SectionName));
        services.AddSingleton<IValidateOptions<FeatureChangeWebhookOptions>, FeatureChangeWebhookOptionsValidator>();
        services.AddOptions<FeatureChangeWebhookOptions>()
            .Bind(configuration.GetSection(FeatureChangeWebhookOptions.SectionName))
            .ValidateOnStart();
        services.TryAddSingleton<RealtimeCapabilityLimits>();
        services.AddSingleton(sp => new PostgresFeatureChangeLog(
            sp.GetRequiredService<JobStoreDatabase>(),
            sp.GetRequiredService<RealtimeCapabilityLimits>(),
            TimeProvider.System));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRealtimeFamilySource, PostgresFeatureChangeLog>(
            sp => sp.GetRequiredService<PostgresFeatureChangeLog>()));
        services.AddSingleton<PostgresFeatureChangeEventStore>();
        services.AddSingleton<IFeatureChangeEventStore>(sp => sp.GetRequiredService<PostgresFeatureChangeEventStore>());
        services.AddSingleton<IFeatureChangeEventStoreHealth>(sp => sp.GetRequiredService<PostgresFeatureChangeEventStore>());
        services.AddSingleton<IStreamCursorStore, PostgresStreamCursorStore>();

        // Feature-stream session manager and streaming publisher
        services.AddOptions<FeatureStreamOptions>()
            .Bind(configuration.GetSection(FeatureStreamOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<FeatureStreamOptions>, FeatureStreamOptionsValidator>();
        services.AddSingleton<IValidateOptions<FeatureStreamOptions>>(
            _ => new FeatureStreamRealtimeProviderValidator(configuration));
        services.AddSingleton<FeatureStreamMetrics>();
        services.AddSingleton<FeatureStreamRoutabilityGuard>();
        services.AddSingleton<FeatureStreamSessionManager>(sp =>
            new FeatureStreamSessionManager(
                sp.GetRequiredService<IOptions<FeatureStreamOptions>>(),
                sp.GetRequiredService<ILogger<FeatureStreamSessionManager>>(),
                sp.GetRequiredService<FeatureStreamMetrics>(),
                routabilityGuard: sp.GetRequiredService<FeatureStreamRoutabilityGuard>(),
                serviceScopeFactory: sp.GetRequiredService<IServiceScopeFactory>()));
        // Broker-agnostic event-bus sinks. The publish path fans committed
        // feature-change events out to every registered sink through the broadcaster.
        // Sinks are off by default; the no-op sink keeps the fan-out path exercised
        // and observable. The concrete Kafka and NATS JetStream adapters below
        // register additional sinks when enabled (they require a live broker).
        services.AddOptions<FeatureChangeEventSinkOptions>()
            .Bind(configuration.GetSection(FeatureChangeEventSinkOptions.SectionName));
        services.AddSingleton<IFeatureChangeEventSink, NoOpFeatureChangeEventSink>();

        // Kafka sink adapter. Bound and validated always, but the producer
        // and sink are only registered when the adapter is enabled so deployments
        // without Kafka never construct a broker client. The sink publishes with an
        // idempotent producer (producer-side exactly-once) and routes failed
        // deliveries to a dead-letter topic.
        services.AddOptions<KafkaFeatureChangeEventSinkOptions>()
            .Bind(configuration.GetSection(KafkaFeatureChangeEventSinkOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<
            IValidateOptions<KafkaFeatureChangeEventSinkOptions>,
            KafkaFeatureChangeEventSinkOptionsValidator>();
        if (configuration.GetValue<bool>($"{KafkaFeatureChangeEventSinkOptions.SectionName}:Enabled"))
        {
#if HONUA_EXCLUDE_EVENT_BROKERS
            throw EventBrokerNotIncluded(KafkaFeatureChangeEventSinkOptions.SectionName);
#else
            services.AddSingleton<IKafkaEventProducer, ConfluentKafkaEventProducer>();
            services.AddSingleton<IFeatureChangeEventSink, KafkaFeatureChangeEventSink>();
#endif
        }

        // NATS JetStream sink adapter. Bound and validated always, but the
        // producer and sink are only registered when the adapter is enabled so
        // deployments without NATS never open a JetStream connection. The sink
        // publishes with optional message deduplication (publish-side
        // exactly-once) and routes failed deliveries to a dead-letter subject.
        services.AddOptions<NatsFeatureChangeEventSinkOptions>()
            .Bind(configuration.GetSection(NatsFeatureChangeEventSinkOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<
            IValidateOptions<NatsFeatureChangeEventSinkOptions>,
            NatsFeatureChangeEventSinkOptionsValidator>();
        if (configuration.GetValue<bool>($"{NatsFeatureChangeEventSinkOptions.SectionName}:Enabled"))
        {
#if HONUA_EXCLUDE_EVENT_BROKERS
            throw EventBrokerNotIncluded(NatsFeatureChangeEventSinkOptions.SectionName);
#else
            services.AddSingleton<INatsEventProducer, NatsJetStreamEventProducer>();
            services.AddSingleton<IFeatureChangeEventSink, NatsFeatureChangeEventSink>();
#endif
        }

        services.AddSingleton<FeatureChangeEventSinkBroadcaster>();
        // A primary provider other than PostgreSQL registers no data source, so it has no realtime tail
        // or change log; its edits still reach the sinks.
        services.AddSingleton<IFeatureChangeEventPublisher>(sp =>
        {
            var hasSystemDatabase = sp.GetService<NpgsqlDataSource>() is not null;
            return new FeatureStreamPublisher(
                hasSystemDatabase ? sp.GetRequiredService<IRealtimeWakeSignal>() : null,
                hasSystemDatabase ? sp.GetRequiredService<PostgresFeatureChangeLog>() : null,
                sp.GetRequiredService<ILogger<FeatureStreamPublisher>>(),
                sp.GetRequiredService<FeatureChangeEventSinkBroadcaster>());
        });
        services.AddSingleton<FeatureMutationEventService>();

        // Feature-change transactional outbox: capability provider, dispatcher, health,
        // and metrics. The outbox repository itself is registered by the active provider's
        // service-collection extension (Postgres registers a working repository; SQL Server and
        // DuckDB register only the capability provider since they do not support feature writes).
        services.AddSingleton<
            IValidateOptions<OutboxDispatcherOptions>,
            OutboxDispatcherOptionsValidator>();
        services.AddOptions<OutboxDispatcherOptions>()
            .Bind(configuration.GetSection(OutboxDispatcherOptions.SectionName))
            .ValidateOnStart();
        // Default capability provider for hosts that bypass RegisterInfrastructureServices (test
        // factories). The active provider's extension uses AddSingleton, so when it runs first
        // it wins over this TryAdd; when infrastructure registration is skipped, the dispatcher
        // still constructs and immediately exits because SupportsTransactionalOutbox is false.
        services.TryAddSingleton<IOutboxCapabilityProvider, NoOpOutboxCapabilityProvider>();
        services.AddSingleton<OutboxMetrics>();
        // Shared by the outbox repository (wakes on a local outbox write) and the dispatcher's idle pacer.
        services.TryAddSingleton(typeof(PollWakeSignal<>));
        services.AddSingleton<OutboxDispatcherBackgroundService>();
        services.AddSingleton<IOutboxHealth>(sp =>
            sp.GetRequiredService<OutboxDispatcherBackgroundService>());
        var plane = surfacePlane ?? ServerSurfacePlaneSelection.All;
        AddFeatureEventBackgroundServices(services, configuration, plane);
        AddFeatureStreamConformanceAndWebhookServices(services, configuration, plane);
        return services;
    }

    private static void AddFeatureEventBackgroundServices(
        IServiceCollection services,
        IConfiguration configuration,
        ServerSurfacePlaneSelection surfacePlane)
    {
        var includeAdminWriters = surfacePlane.IncludesAdmin;
        var hostDatabasePollingLoops = ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration);
        if (includeAdminWriters && hostDatabasePollingLoops)
        {
            services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcherBackgroundService>());
        }

        services.AddScoped<FeatureStreamDependencies>();
        services.AddHostedService<FeatureStreamHeartbeatService>();
        if (hostDatabasePollingLoops)
        {
            services.AddHostedService(FeatureStreamRealtimeRelay.Create);
            if (includeAdminWriters)
            {
                services.AddHostedService<EditedLayerExtentRefreshService>();
            }
        }
    }

    private static void AddFeatureStreamConformanceAndWebhookServices(
        IServiceCollection services,
        IConfiguration configuration,
        ServerSurfacePlaneSelection surfacePlane)
    {
        services.AddOptions<FeatureStreamConformanceOptions>()
            .Bind(configuration.GetSection(FeatureStreamConformanceOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<FeatureStreamConformanceOptions>, FeatureStreamConformanceOptionsValidator>();
        services.AddSingleton<FeatureStreamConformanceRunRegistry>();
        services.AddScoped<FeatureStreamConformanceStore>();
        services.AddScoped<FeatureStreamConformanceService>();
        if (surfacePlane.IncludesAdmin)
        {
            services.AddHostedService<FeatureStreamConformanceSweepService>();
        }

        services.AddResilientHttpClient(
            "feature-change-webhook",
            "feature-change-webhook",
            HttpResiliencePolicies.FastApiDefaults,
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                WebhookDeliveryHelper.PinnedDnsOptions));
        if (surfacePlane.IncludesAdmin && configuration.GetValue<bool>($"{FeatureChangeWebhookOptions.SectionName}:Enabled"))
        {
            services.AddHostedService(sp =>
                new FeatureChangeWebhookDispatcher(
                    sp.GetRequiredService<IFeatureChangeEventStore>(),
                    sp.GetRequiredService<IStreamCursorStore>(),
                    sp.SharedLeaseStore(),
                    sp.GetRequiredService<IHttpClientFactory>(),
                    sp.GetRequiredService<IOptions<FeatureChangeWebhookOptions>>(),
                    sp.GetRequiredService<ILogger<FeatureChangeWebhookDispatcher>>())
                {
                    Notices = sp.GetService<IOpsNoticeSink>()
                });
        }
    }

#if HONUA_EXCLUDE_EVENT_BROKERS
    // The PostGIS-only default image compiles out the Kafka/NATS clients.
    // Refuse to start rather than silently dropping events an operator asked for.
    private static InvalidOperationException EventBrokerNotIncluded(string sectionName) =>
        new($"{sectionName}:Enabled is true, but this build excludes the Kafka and NATS event-bus " +
            "clients (HonuaIncludeEventBrokers=false, the default for HonuaStoreProfile=postgis). " +
            "Use an image built with HonuaStoreProfile=full or HonuaIncludeEventBrokers=true.");
#endif
}
