// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Infrastructure.Authentication;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Abstractions;
using Honua.Server.Features.Streaming;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Features.Realtime;

// The realtime event log and the fan-out provider (ADR-0085). This is the only place that names a
// concrete provider; everything else depends on IRealtimeFanoutProvider. Safe to call more than once.
internal static class RealtimeServiceCollectionExtensions
{
    private const string DeploymentModeKey = "Deployment:Mode";
    private const string MultiNodeMode = "MultiNode";

    // The log, its options, its retention sweep and the startup write of per-family retention.
    public static IServiceCollection AddRealtimeEventLog(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<RealtimeOptions>().Bind(configuration.GetSection(RealtimeOptions.SectionName)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RealtimeOptions>, RealtimeOptionsValidator>());
        services.TryAddSingleton(provider => new PostgresRealtimeEventLog(provider.GetRequiredService<JobStoreDatabase>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IExpiredRowSweep, PostgresRealtimeEventLog>(
            provider => provider.GetRequiredService<PostgresRealtimeEventLog>()));
        if (!ControlPlaneLambdaConnectionRelease.IsEventHandlerProfile(configuration))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RealtimeRetentionStartupService>(
                provider => new RealtimeRetentionStartupService(
                    provider.GetService<NpgsqlDataSource>() is null ? null : provider.GetRequiredService<PostgresRealtimeEventLog>(),
                    provider.GetRequiredService<IOptions<RealtimeOptions>>(),
                    provider.GetRequiredService<ILogger<RealtimeRetentionStartupService>>())));
        }
        return services;
    }

    // The fan-out provider chosen by Realtime:Provider, and on hosts that run database polling
    // loops the service that follows the log (with the listener for the PostgreSQL provider). A
    // frozen serverless handler must hold no listener and follow no log.
    public static IServiceCollection AddRealtimeFanout(
        this IServiceCollection services,
        IConfiguration configuration,
        bool hostsDatabasePollingLoops)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddRealtimeEventLog(configuration);
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddSingleton<IRealtimeStreamLifecycle, RealtimeStreamLifecycle>();
        services.TryAddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<RealtimeOptions>>().Value;
            return new RealtimeNotificationSessionLimiter(new RealtimeNotificationSessionLimits(
                options.MaxNotificationSessionsPerPrincipal,
                options.MaxNotificationSessionsPerTenant,
                options.MaxNotificationSessionsPerNode));
        });
        AddSecurityAwareDispatcher(services, configuration);
        services.TryAddSingleton<IRealtimeTransactionWriter, RealtimeTransactionWriter>();
        services.TryAddSingleton<IRealtimeWakeSignal>(provider => provider.GetRequiredService<RealtimeDispatcher>());
        services.TryAddSingleton<RealtimePresenceBatcher>();

        var crossNode = UsesPostgresProvider(configuration);
        services.TryAddSingleton<IRealtimeFanoutProvider>(provider =>
        {
            var log = provider.GetRequiredService<PostgresRealtimeEventLog>();
            var dispatcher = provider.GetRequiredService<RealtimeDispatcher>();
            var presence = provider.GetRequiredService<RealtimePresenceBatcher>();
            var leases = provider.GetService<ILeaseStore>();
            return crossNode
                ? new PostgresRealtimeFanoutProvider(log, dispatcher, presence, leases)
                : new InProcessRealtimeFanoutProvider(log, dispatcher, presence, leases);
        });

        services.TryAddSingleton<IOptionalRealtimeFanout>(provider => new OptionalRealtimeFanout(
            provider.GetService<NpgsqlDataSource>() is null ? null : provider.GetRequiredService<IRealtimeFanoutProvider>()));

        if (crossNode)
        {
            AddListener(services, configuration);
        }

        if (hostsDatabasePollingLoops)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, LiveStreamSecurityRegistry>(
                provider => provider.GetRequiredService<LiveStreamSecurityRegistry>()));
            AddTailService(services, configuration);
            AddStreamLifecycleServices(services);
        }

        return services;
    }

    // Every task consumes security events, so each dispatcher refreshes its own streams.
    private static void AddSecurityAwareDispatcher(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<LiveStreamSecurityOptions>().Bind(configuration.GetSection(RealtimeOptions.SectionName))
            .Validate(value => value.SecurityBackstopInterval > TimeSpan.Zero && value.SecurityBackstopInterval <= TimeSpan.FromSeconds(30),
                "Realtime:SecurityBackstopInterval must be greater than zero and at most 30 seconds.").ValidateOnStart();
        services.TryAddSingleton<LiveStreamSecurityRegistry>();
        services.TryAddSingleton(provider => new RealtimeDispatcher(
            provider.GetRequiredService<PostgresRealtimeEventLog>(),
            provider.GetServices<IRealtimeFamilySource>(),
            provider.GetRequiredService<IOptions<RealtimeOptions>>(),
            provider.GetRequiredService<ILogger<RealtimeDispatcher>>())
        {
            Security = provider.GetService<LiveStreamSecurityRegistry>()
        });
    }

    private static void AddStreamLifecycleServices(IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RealtimeQueueUsageSampler>(
            provider => new RealtimeQueueUsageSampler(
                provider.GetService<NpgsqlDataSource>() is null ? null : provider.GetService<ILeaseStore>(),
                token => provider.GetRequiredService<PostgresRealtimeEventLog>().ReadNotificationQueueUsageAsync(token),
                provider.GetRequiredService<ILogger<RealtimeQueueUsageSampler>>())
            {
                Clock = provider.GetRequiredService<TimeProvider>()
            }));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RealtimeDrainHostedService>(
            provider => new RealtimeDrainHostedService(
                provider.GetRequiredService<IRealtimeStreamLifecycle>(),
                provider.GetService<IHostApplicationLifetime>())));
    }

    private static void AddTailService(IServiceCollection services, IConfiguration configuration)
    {
        var crossNode = UsesPostgresProvider(configuration);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RealtimeTailBackgroundService>(
            provider =>
            {
                var hasDatabase = provider.GetService<NpgsqlDataSource>() is not null;
                return new RealtimeTailBackgroundService(
                    hasDatabase ? provider.GetRequiredService<RealtimeDispatcher>() : null,
                    hasDatabase ? provider.GetRequiredService<RealtimePresenceBatcher>() : null,
                    hasDatabase && crossNode ? provider.GetRequiredService<RealtimeListener>() : null,
                    provider.GetRequiredService<IOptions<RealtimeOptions>>(),
                    provider.GetRequiredService<ILogger<RealtimeTailBackgroundService>>())
                {
                    StreamLifecycle = provider.GetRequiredService<IRealtimeStreamLifecycle>()
                };
            }));
    }

    private static void AddListener(IServiceCollection services, IConfiguration configuration)
    {
        var listenerConnectionString = configuration.GetConnectionString(RealtimeOptions.ListenerConnectionStringName);
        services.TryAddSingleton(provider => RealtimeListener.Create(
            string.IsNullOrWhiteSpace(listenerConnectionString)
                ? provider.GetService<NpgsqlDataSource>()?.ConnectionString
                : listenerConnectionString,
            provider.GetRequiredService<IOptions<RealtimeOptions>>(),
            provider.GetRequiredService<ILogger<RealtimeListener>>()));
    }

    // auto follows Deployment:Mode, as the collaboration topology does.
    internal static bool UsesPostgresProvider(IConfiguration configuration)
    {
        var configured = configuration[$"{RealtimeOptions.SectionName}:{nameof(RealtimeOptions.Provider)}"];
        if (string.IsNullOrWhiteSpace(configured) || RealtimeProviderNames.Is(configured, RealtimeProviderNames.Auto))
        {
            return string.Equals(configuration[DeploymentModeKey], MultiNodeMode, StringComparison.OrdinalIgnoreCase);
        }

        if (!RealtimeProviderNames.IsKnown(configured))
        {
            throw new InvalidOperationException($"Realtime:Provider must be auto, in-process or postgres; it is '{configured}'.");
        }

        return RealtimeProviderNames.Is(configured, RealtimeProviderNames.Postgres);
    }
}

internal sealed record OptionalRealtimeFanout(IRealtimeFanoutProvider? Provider) : IOptionalRealtimeFanout;
