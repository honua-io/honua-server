// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit.Receipts;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Server.Features.Capabilities;
using Honua.Server.Features.Collaboration.FeatureLocks;
using Honua.Server.Features.ControlPlane;
using Honua.Ai.Protocols.Mcp;
using Honua.ControlPlane;
using Honua.Infrastructure.Authentication;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Infrastructure.Caching;
using Honua.Server.Features.Infrastructure.Coordination;
using Honua.Server.Features.Infrastructure.Progress;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Orchestration;
using Honua.Server.Features.Infrastructure.SecurityState;
using Honua.Server.Features.Infrastructure.McpSessions;
using Honua.Server.Features.Realtime;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Startup;

// The stores that every node of a deployment shares through the system database. They resolve the
// data source when first used, so a host whose data source is registered later still composes them.
internal static class PostgresSharedStateRegistration
{
    private const string SystemSchemaKey = "Database:Schema";

    public static IServiceCollection AddPostgresSharedState(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<ControlPlaneRetentionOptions>()
            .Bind(configuration.GetSection(ControlPlaneRetentionOptions.SectionName));
        services.AddSingleton<IValidateOptions<ControlPlaneRetentionOptions>, ControlPlaneRetentionOptionsValidator>();
        services.AddCapabilitiesOmissionStore(configuration);
        services.AddOptions<JobStoreOptions>();
        services.AddPostgresConfigurationStores();
        services.TryAddSingleton(provider => new JobStoreDatabase(
            provider.GetRequiredService<NpgsqlDataSource>(),
            configuration[SystemSchemaKey],
            provider.GetService<ILogger<JobStoreDatabase>>())
        {
            Secrets = provider.GetRequiredService<IExecutionJobSecretProtector>(),
        });
        // One wake signal per store kind, shared by the store that rings it and the loops that wait on it.
        services.TryAddSingleton(typeof(PollWakeSignal<>));
        services.TryAddSingleton<PostgresExecutionJobStore>();
        services.TryAddSingleton<PostgresLeaseStore>();
        services.AddSharedCacheCoordination();

        services.TryAddSingleton(provider => new ControlPlaneStorage(
            provider.GetRequiredService<JobStoreDatabase>(),
            provider.GetRequiredService<ILeaseStore>())
        {
            Realtime = provider.GetService<IControlPlaneRealtimeWriter>()
        });
        services.TryAddSingleton<WorkflowOperationRetention>();
        services.TryAddSingleton<PostgresOperationProposalStore>();
        services.TryAddSingleton<PostgresOpsNotificationStore>();
        services.TryAddSingleton<IOpsFindingEpisodeReader>(provider => provider.GetRequiredService<PostgresOpsNotificationStore>());
        services.TryAddSingleton<PostgresWorkflowOperationStore>();
        services.TryAddSingleton<PostgresOperationInstanceStore>();
        services.TryAddSingleton(provider => new PostgresOperationSecretStore(
            provider.GetRequiredService<NpgsqlDataSource>(),
            provider.GetRequiredService<JobStoreDatabase>(),
            provider.GetRequiredService<ManagedDataProtection>()));
        services.TryAddSingleton<PostgresUniversalProgressStore>();
        services.TryAddSingleton(provider => new PostgresTokenReplayStore(
            provider.GetRequiredService<NpgsqlDataSource>(),
            provider.GetRequiredService<JobStoreDatabase>()));
        services.TryAddSingleton<PostgresSecurityTokenStore>();
        services.AddSharedOrLocal<ISecurityTokenStore, PostgresSecurityTokenStore>(static () => new InMemorySecurityTokenStore());
        services.AddSharedOrLocal<IIdempotencyReservationStore, PostgresIdempotencyReservationStore>(
            static () => new InMemoryIdempotencyReservationStore());
        services.AddSharedOrLocal<ITokenReplayStore, PostgresTokenReplayStore>(static () => new InMemoryTokenReplayStore());
        services.AddSharedOrLocal<IVersionJobStore, PostgresVersionJobStore>(static () => new InMemoryVersionJobStore());
        services.AddSharedOrLocal<ITileCacheGenerationCheckpointStore, PostgresTileCacheGenerationCheckpointStore>(
            static () => new InMemoryTileCacheGenerationCheckpointStore());
        services.TryAddSingleton<PostgresMcpSessionStore>();
        // Without a system database there is no shared session store (deliberately null), and the
        // MCP session manager keeps sessions in process.
        services.TryAddSingleton<IMcpSessionStore>(provider =>
            provider.GetService<NpgsqlDataSource>() is not null ? provider.GetRequiredService<PostgresMcpSessionStore>() : null!);

        services.TryAddSingleton(provider => new PostgresAuthenticationFailureLedger(
            provider.GetRequiredService<JobStoreDatabase>(),
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthenticationFailureLimiterOptions>>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System));
        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            services.AddSharedAuthenticationFailures();
        }

        services.AddOAuthScopeCatalogue();
        services.AddFeatureLockStore();
        services.AddMcpProvenanceReceiptStore();
        services.AddRetentionSweeps();
        services.AddRealtimeEventLog(configuration);
        return services;
    }

    private static void AddCapabilitiesOmissionStore(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CapabilitiesOmissionStoreOptions>()
            .Bind(configuration.GetSection(CapabilitiesOmissionStoreOptions.SectionName));
        services.AddSingleton<IValidateOptions<CapabilitiesOmissionStoreOptions>, CapabilitiesOmissionStoreOptionsValidator>();
        services.TryAddSingleton<PostgresCapabilitiesOmissionStore>();
        services.RemoveAll<ICapabilitiesOmissionStore>();
        services.AddSingleton<ICapabilitiesOmissionStore>(static provider =>
            provider.GetService<NpgsqlDataSource>() is not null
                ? provider.GetRequiredService<PostgresCapabilitiesOmissionStore>()
                : new InMemoryCapabilitiesOmissionStore(
                    provider.GetService<Microsoft.Extensions.Options.IOptions<CapabilitiesOmissionStoreOptions>>(),
                    provider.GetService<TimeProvider>()));
    }

    private static void AddFeatureLockStore(this IServiceCollection services)
    {
        // Replace only the built-in default when protocol registration ran first.
        // Explicit customer stores and repeated shared-state composition remain intact.
        foreach (var descriptor in services.Where(item =>
            item.ServiceType == typeof(IFeatureLockService) &&
            item.ImplementationType == typeof(InMemoryFeatureLockService)).ToArray())
        {
            services.Remove(descriptor);
        }
        services.TryAddSingleton<PostgresFeatureLockService>();
        services.TryAddSingleton<IFeatureLockService>(provider =>
            provider.GetService<NpgsqlDataSource>() is not null
                ? provider.GetRequiredService<PostgresFeatureLockService>()
                : new InMemoryFeatureLockService(provider.GetService<TimeProvider>()));
    }

    private static void AddMcpProvenanceReceiptStore(this IServiceCollection services)
    {
        foreach (var descriptor in services.Where(item =>
            item.ServiceType == typeof(IMcpProvenanceReceiptStore) &&
            item.ImplementationType == typeof(InMemoryMcpProvenanceReceiptStore)).ToArray())
        {
            services.Remove(descriptor);
        }

        services.TryAddSingleton<PostgresMcpProvenanceReceiptStore>(provider =>
            new PostgresMcpProvenanceReceiptStore(
                provider.GetRequiredService<JobStoreDatabase>(),
                provider.GetService<TimeProvider>()));
        services.TryAddSingleton<IMcpProvenanceReceiptStore>(provider =>
            provider.GetService<NpgsqlDataSource>() is not null
                ? provider.GetRequiredService<PostgresMcpProvenanceReceiptStore>()
                : new InMemoryMcpProvenanceReceiptStore(timeProvider: provider.GetService<TimeProvider>()));
    }

    private static void AddSharedCacheCoordination(this IServiceCollection services)
    {
        services.TryAddSingleton<PostgresCdnPurgeBudget>();
        services.TryAddSingleton<ICdnPurgeBudget>(provider =>
            provider.GetService<NpgsqlDataSource>() is not null
                ? provider.GetRequiredService<PostgresCdnPurgeBudget>()
                : null!);
        // A host with no system database runs one node and has no lease store (deliberately null),
        // so callers that ask with GetService fall back to in-process coordination.
        services.TryAddSingleton<ILeaseStore>(provider =>
            provider.GetService<NpgsqlDataSource>() is not null ? provider.GetRequiredService<PostgresLeaseStore>() : null!);
    }

    // Without a system database the shared view is deliberately null and failed sign-ins are counted per instance.
    private static void AddSharedAuthenticationFailures(this IServiceCollection services)
    {
        services.TryAddSingleton<SharedAuthenticationFailures>(provider =>
            provider.GetService<NpgsqlDataSource>() is not null
                ? new SharedAuthenticationFailures(
                    provider.GetRequiredService<PostgresAuthenticationFailureLedger>(),
                    provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthenticationFailureLimiterOptions>>(),
                    provider.GetService<TimeProvider>() ?? TimeProvider.System)
                : null!);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SharedAuthenticationFailureSync>(provider =>
            new SharedAuthenticationFailureSync(
                provider.GetService<SharedAuthenticationFailures>(),
                provider.GetService<TimeProvider>() ?? TimeProvider.System,
                provider.GetRequiredService<ILogger<SharedAuthenticationFailureSync>>())));

        // Replace only the built-in limiter; a limiter a host or test registered itself stays.
        foreach (var descriptor in services.Where(item =>
            item.ServiceType == typeof(IAuthenticationFailureLimiter) &&
            item.ImplementationType == typeof(AuthenticationFailureLimiter)).ToArray())
        {
            services.Remove(descriptor);
        }
        services.TryAddSingleton<IAuthenticationFailureLimiter>(provider => new AuthenticationFailureLimiter(
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthenticationFailureLimiterOptions>>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetRequiredService<ILogger<AuthenticationFailureLimiter>>())
        {
            Shared = provider.GetService<SharedAuthenticationFailures>(),
        });
    }

    private static void AddOAuthScopeCatalogue(this IServiceCollection services)
    {
        // Replace only the built-in default when protocol registration ran first.
        // Explicit customer stores and repeated shared-state composition remain intact.
        foreach (var descriptor in services.Where(item =>
            item.ServiceType == typeof(IOAuthScopeCatalogue) &&
            item.ImplementationType == typeof(InMemoryOAuthScopeCatalogue)).ToArray())
        {
            services.Remove(descriptor);
        }
        services.TryAddSingleton<IOAuthScopeCatalogue>(provider =>
            provider.GetService<NpgsqlDataSource>() is not null
                ? new PostgresOAuthScopeCatalogue(provider.GetRequiredService<JobStoreDatabase>())
                : new InMemoryOAuthScopeCatalogue());
    }

    private static void AddRetentionSweeps(this IServiceCollection services)
    {
        services.AddRetentionSweep<PostgresOperationProposalStore>();
        services.AddRetentionSweep<PostgresWorkflowOperationStore>();
        services.AddRetentionSweep<PostgresOperationInstanceStore>();
        services.AddRetentionSweep<PostgresOperationSecretStore>();
        services.AddRetentionSweep<PostgresUniversalProgressStore>();
        services.AddRetentionSweep<PostgresVersionJobStore>();
        services.AddRetentionSweep<PostgresTileCacheGenerationCheckpointStore>();
        services.AddRetentionSweep<PostgresCapabilitiesOmissionStore>();
        services.AddRetentionSweep<PostgresSecurityTokenStore>();
        services.AddRetentionSweep<PostgresAuthenticationFailureLedger>();
        services.AddRetentionSweep<PostgresTokenReplayStore>();
        services.AddRetentionSweep<PostgresIdempotencyReservationStore>();
        services.AddRetentionSweep<PostgresMcpSessionStore>();
        services.AddRetentionSweep<PostgresMcpProvenanceReceiptStore>();
        services.AddRetentionSweep<PostgresFeatureLockService>();
        services.TryAddSingleton<PostgresWorkflowRunStore>();
        services.AddRetentionSweep<PostgresWorkflowRunStore>();
        services.TryAddSingleton<PostgresFeatureChangeCompactor>();
        services.AddRetentionSweep<PostgresFeatureChangeCompactor>();
        services.TryAddSingleton<PostgresFeatureChangeOutboxRetention>();
        services.AddRetentionSweep<PostgresFeatureChangeOutboxRetention>();
    }

    // The lease store needs the system database; a host without one has no shared leases.
    public static ILeaseStore? SharedLeaseStore(this IServiceProvider provider)
        => provider.GetService<NpgsqlDataSource>() is null ? null : provider.GetService<ILeaseStore>();

    // The shared store on a host with a system database, a process-local one otherwise.
    private static void AddSharedOrLocal<TService, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TShared>(
        this IServiceCollection services, Func<TService> local)
        where TService : class
        where TShared : class, TService
    {
        services.TryAddSingleton<TShared>();
        services.RemoveAll<TService>();
        services.AddSingleton<TService>(provider =>
            provider.GetService<NpgsqlDataSource>() is not null ? provider.GetRequiredService<TShared>() : local());
    }

    // Registered once per store however often the shared state is added.
    private static void AddRetentionSweep<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>(
        this IServiceCollection services)
        where TStore : class, IExpiredRowSweep
        => services.TryAddEnumerable(ServiceDescriptor.Singleton<IExpiredRowSweep, TStore>(
            provider => provider.GetRequiredService<TStore>()));
}

// A registry that keeps nothing in the database has nothing for the retention sweep to delete.
internal sealed class NoExpiredRows : IExpiredRowSweep
{
    public static readonly NoExpiredRows Instance = new();

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken) => Task.FromResult(0);
}
