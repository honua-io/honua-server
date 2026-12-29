// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Honua.Core.Features.Temporal;

public static class TemporalServiceCollectionExtensions
{
    public static IServiceCollection AddTemporalHistory(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<ITemporalHistoryService>(CreateHistoryService);

        // Slices 2-5: checkpoint resolution, masking policy, and governed-rollback runner. The
        // provider-backed ITemporalHistoryStore is registered by the active data provider (Postgres
        // registers the change-log reader; read-only providers register a no-op).
        // Universal fallback history store (no-op). The Postgres provider registers the change-log reader
        // after this call, which wins for resolution; read-only providers keep this no-op.
        services.TryAddScoped<ITemporalHistoryStore, NoOpTemporalHistoryStore>();
        services.TryAddScoped<ITemporalCheckpointResolver, TemporalCheckpointResolver>();
        services.TryAddScoped<ITemporalMaskingPolicy>(static provider =>
            new LayerReadSecurityTemporalMaskingPolicy(LayerReadSecurityResolver.FromServices(provider)));
        services.TryAddSingleton<InProcessTemporalCorrectiveJobSink>();
        services.AddHostedService(static provider => provider.GetRequiredService<InProcessTemporalCorrectiveJobSink>());
        services.TryAddScoped<ITemporalCorrectiveJobSink, TenantOwnedTemporalCorrectiveJobSink>();
        services.TryAddScoped<ITemporalRollbackRunner, TemporalRollbackRunner>();
        services.TryAddScoped(CreateRollbackExecution);
        return services;
    }

    private static TemporalHistoryService CreateHistoryService(IServiceProvider provider)
        => new(new TemporalHistoryDependencies
        {
            GraphProvider = provider.GetRequiredService<IMetadataV2GraphProvider>(),
            ChangeTracker = provider.GetRequiredService<IChangeTracker>(),
            FeatureReader = provider.GetRequiredService<IFeatureReader>(),
            HistoryStore = provider.GetRequiredService<ITemporalHistoryStore>(),
            CheckpointResolver = provider.GetRequiredService<ITemporalCheckpointResolver>(),
            MaskingPolicy = provider.GetRequiredService<ITemporalMaskingPolicy>(),
            RollbackRunner = provider.GetRequiredService<ITemporalRollbackRunner>(),
            ReadSecurity = LayerReadSecurityResolver.FromServices(provider),
            RlsPolicyStore = provider.GetService<IRlsPolicyStore>(),
            FieldMaskPolicyStore = provider.GetService<IFieldMaskPolicyStore>(),
        });

    private static TemporalRollbackExecution CreateRollbackExecution(IServiceProvider provider)
        => new(new TemporalRollbackDependencies
        {
            HistoryStore = provider.GetRequiredService<ITemporalHistoryStore>(),
            FeatureWriter = provider.GetRequiredService<IFeatureWriter>(),
            ChangeTracker = provider.GetRequiredService<IChangeTracker>(),
            Announcer = provider.GetRequiredService<ITemporalRollbackAnnouncer>(),
            ReadSecurity = LayerReadSecurityResolver.FromServices(provider),
            RlsPolicyStore = provider.GetService<IRlsPolicyStore>(),
            FieldMaskPolicyStore = provider.GetService<IFieldMaskPolicyStore>(),
            GraphProvider = provider.GetService<IMetadataV2GraphProvider>(),
        });
}
