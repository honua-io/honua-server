// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Core.Features.Temporal;

public static class TemporalServiceCollectionExtensions
{
    public static IServiceCollection AddTemporalHistory(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<ITemporalHistoryService, TemporalHistoryService>();

        // Slices 2-5: checkpoint resolution, masking policy, and governed-rollback runner. The
        // provider-backed ITemporalHistoryStore is registered by the active data provider (Postgres
        // registers the change-log reader; read-only providers register a no-op).
        // Universal fallback history store (no-op). The Postgres provider registers the change-log reader
        // after this call, which wins for resolution; read-only providers keep this no-op.
        services.TryAddScoped<ITemporalHistoryStore, NoOpTemporalHistoryStore>();
        services.TryAddScoped<ITemporalCheckpointResolver, TemporalCheckpointResolver>();
        services.TryAddSingleton<ITemporalMaskingPolicy, PassthroughTemporalMaskingPolicy>();
        services.TryAddSingleton<InProcessTemporalCorrectiveJobSink>();
        services.TryAddScoped<ITemporalCorrectiveJobSink, TenantOwnedTemporalCorrectiveJobSink>();
        services.TryAddScoped<ITemporalRollbackRunner>(static provider => new TemporalRollbackRunner(
            new TemporalRollbackDependencies
            {
                HistoryStore = provider.GetRequiredService<ITemporalHistoryStore>(),
                FeatureWriter = provider.GetRequiredService<IFeatureWriter>(),
                ChangeTracker = provider.GetRequiredService<IChangeTracker>(),
                JobSink = provider.GetRequiredService<ITemporalCorrectiveJobSink>(),
                ScopeFactory = provider.GetRequiredService<IServiceScopeFactory>()
            }));
        return services;
    }
}
