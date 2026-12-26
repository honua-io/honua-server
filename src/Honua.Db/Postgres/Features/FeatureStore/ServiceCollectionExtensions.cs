// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.SpatialAnalytics.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.SpatialAnalytics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore;

internal sealed class PostgresFeaturePlannerOptions
{
    public bool? PreferSerialBoundedSpatialReads { get; init; }
    public bool DisableJitForSourceSpatialCounts { get; init; }
    public bool? PreferSerialSourceSpatialCounts { get; init; }
    public bool ForceCustomPlanForPointViewports { get; init; }
    public bool ReuseTableTotals { get; init; } = true;

    public static PostgresFeaturePlannerOptions FromConfiguration(IConfiguration configuration) => new()
    {
        PreferSerialBoundedSpatialReads = configuration.GetValue<bool?>("Database:PreferSerialBoundedSpatialReads"),
        DisableJitForSourceSpatialCounts = configuration.GetValue<bool>("Database:DisableJitForSourceSpatialCounts"),
        PreferSerialSourceSpatialCounts = configuration.GetValue<bool?>("Database:PreferSerialSourceSpatialCounts"),
        ForceCustomPlanForPointViewports = configuration.GetValue<bool>("Database:ForceCustomPlanForPointViewports"),
        ReuseTableTotals = configuration.GetValue("Database:ReuseTableTotals", defaultValue: true)
    };
}

internal static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRefactoredFeatureStore(this IServiceCollection services, string? schemaName,
        PostgresFeaturePlannerOptions planner)
    {
        var poolProvider = new DefaultObjectPoolProvider();

        // Register object pools for performance optimization
        services.AddSingleton<ObjectPool<StringBuilder>>(_ =>
            poolProvider.Create(new Services.StringBuilderPooledObjectPolicy()));

        services.AddSingleton<ObjectPool<Dictionary<string, object?>>>(_ =>
            poolProvider.Create(new DictionaryPooledObjectPolicy()));

        // Register core feature store services
        services.AddSingleton<IGeometryProcessor>(provider =>
        {
            var limits = provider.GetService<IOptions<LimitsOptions>>()?.Value?.Geometry;
            var geoJsonPrecision = limits?.MaxCoordinatePrecision ?? FeatureQueryEncoding.GeometryTextPrecision;
            return new GeometryProcessor(geoJsonPrecision);
        });

        services.AddScoped<IFeatureCacheManager>(provider =>
        {
            var connectionProvider = provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>();
            var logger = provider.GetRequiredService<ILogger<FeatureCacheManager>>();
            return new FeatureCacheManager(connectionProvider, logger, schemaName)
            {
                FeatureSchemaName = provider.GetService<ISchemaContext>()?.CurrentSchema ?? schemaName
            };
        });

        services.AddScoped<IFeatureQueryBuilder>(provider =>
        {
            var stringBuilderPool = provider.GetRequiredService<ObjectPool<StringBuilder>>();
            var geometryProcessor = provider.GetRequiredService<IGeometryProcessor>();
            var featureSchema = provider.GetService<ISchemaContext>()?.CurrentSchema ?? schemaName;
            return new FeatureQueryBuilder(stringBuilderPool, geometryProcessor, featureSchema);
        });

        services.AddScoped<IFeatureDataAccess>(provider =>
        {
            var featureSchema = provider.GetService<ISchemaContext>()?.CurrentSchema ?? schemaName;
            var dependencies = new FeatureDataAccessDependencies(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<IGeometryProcessor>(),
                provider.GetRequiredService<IFeatureCacheManager>(),
                provider.GetRequiredService<ObjectPool<Dictionary<string, object?>>>(),
                provider.GetService<PreparedStatementCache>(),
                provider.GetRequiredService<ILogger<FeatureDataAccess>>(),
                provider.GetService<IOptions<PerformanceMonitoringOptions>>(),
                provider.GetService<IOptions<LimitsOptions>>(),
                provider.GetService<IPerformanceMonitor>(),
                schemaName,
                provider.GetService<Honua.Db.Postgres.Features.Infrastructure.Events.Outbox.IFeatureChangeOutboxWriter>(),
                provider.GetService<IFeatureAttachmentCleanup>())
            {
                FeatureSchemaName = featureSchema,
                SlowQueryRecorder = provider.GetService<Honua.Core.Features.Observability.Abstractions.ISlowQueryRecorder>(),
            };

            return new FeatureDataAccess(dependencies);
        });

        services.AddScoped<PostgresBoundConnectionProvider>().AddLayerSourceChangeLog(schemaName);

        // Register the main feature store implementation.
        services.AddScoped<PostgresFeatureStoreRefactored>(provider =>
            new PostgresFeatureStoreRefactored(
                provider.GetRequiredService<IFeatureQueryBuilder>(),
                provider.GetRequiredService<IFeatureDataAccess>(),
                provider.GetRequiredService<IFeatureCacheManager>(),
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ObjectPool<Dictionary<string, object?>>>(),
                provider.GetService<IConnectionEncryptionService>(),
                provider.GetService<IFilterExpressionService>(),
                provider.GetService<IMetadataV2GraphProvider>(),
                provider.GetService<ILogger<PostgresStorageMappedFeatureReader>>(),
                provider.GetService<Honua.Core.Features.Authorization.Abstractions.IRowLevelSecurityFilterSource>(),
                provider.GetService<Honua.Core.Features.Authorization.Abstractions.IFieldMaskSource>(),
                PostgresSchemaConfiguration.ResolveFeatureStoreSchema(
                    provider.GetService<ISchemaContext>()?.CurrentSchema ?? schemaName),
                provider.GetRequiredService<PostgresBoundConnectionProvider>(),
                planner.PreferSerialBoundedSpatialReads,
                planner.DisableJitForSourceSpatialCounts,
                preferSerialSourceSpatialCounts: planner.PreferSerialSourceSpatialCounts,
                secretReferenceResolver: provider.GetService<Honua.Core.Features.Security.Abstractions.IRequestSecretReferenceResolver>(),
                resolvedConnectionStringValidator: provider.GetService<Honua.Core.Features.Security.Abstractions.IResolvedConnectionStringValidator>())
            {
                SourceChangeLog = provider.GetService<ILayerSourceChangeLog>(),
                AdmissionGate = provider.GetService<IRuntimeTunableAdmissionGate>(),
                ForceCustomPlanForPointViewports = planner.ForceCustomPlanForPointViewports,
                ReuseTableTotals = planner.ReuseTableTotals
            });

        services.TryAddSingleton<IFeatureEditIdempotencyReceipts>(provider => new PostgresFeatureEditIdempotencyReceipts(
            provider.GetRequiredService<NpgsqlDataSource>(),
            provider.GetService<PostgresSchemaConfiguration>()?.MetadataSchema));

        // Register segregated interfaces
        services.AddScoped<IFeatureDataProvider>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());
        services.AddScoped<IFeatureReader>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());
        services.AddScoped<IFeatureWriter>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());
        services.AddScoped<ITileProvider>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());
        // Related-record queries that involve a source-backed resource (e.g. an imported table) are
        // routed through the storage-bound readers; managed relationships keep the managed store.
        services.AddScoped<IRelationshipStore>(provider => new SourceBackedRelationshipStore(
            provider.GetRequiredService<PostgresFeatureStoreRefactored>(), provider.GetService<IMetadataV2GraphProvider>(),
            provider.GetService<Honua.Core.Features.FeatureStore.Services.FeatureProviderQueryRouter>(),
            provider.GetService<IFilterExpressionService>(),
            provider.GetService<Honua.Core.Features.Authorization.Abstractions.IFieldMaskSource>()));
        services.AddScoped<IGeoJsonFeatureStore>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());
        services.AddScoped<IGeobufFeatureStore>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());
        services.AddScoped<IGmlFeatureStore>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());
        services.AddScoped<IKmlFeatureStore>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());
        services.AddScoped<IStreamingFeatureStore>(provider => provider.GetRequiredService<PostgresFeatureStoreRefactored>());

        // Spatial analytics reader (clustering, spatial join, buffer aggregate, density).
        // Composes the existing query builder + data access pipeline so all observability
        // (slow-query logging, metrics, telemetry) flows through the same code path as
        // statistics, date bins and H3 aggregation. The reader receives the same optional
        // metadata/filter services and request-scoped RLS / field-mask sources as the main
        // feature store, and resolves them through the same LayerReadSecurityResolver, so
        // analytics enforce the read policy a direct query does.
        services.AddScoped<ISpatialAnalyticsReader>(provider =>
            new PostgresSpatialAnalyticsReader(
                provider.GetRequiredService<IFeatureQueryBuilder>(),
                provider.GetRequiredService<IFeatureDataAccess>(),
                provider.GetRequiredService<IFeatureCacheManager>(),
                provider.GetService<IMetadataV2GraphProvider>(),
                provider.GetService<IFilterExpressionService>(),
                provider.GetService<Honua.Core.Features.Authorization.Abstractions.IRowLevelSecurityFilterSource>(),
                provider.GetService<Honua.Core.Features.Authorization.Abstractions.IFieldMaskSource>()));

        // Feature-change transactional outbox. PostgreSQL is the canonical
        // mutation-capable provider so it owns the outbox repository implementation and
        // reports SupportsTransactionalOutbox = true. Both registrations are scoped to
        // match the connection-provider lifetime used by the data access layer.
        services.AddScoped<Honua.Db.Postgres.Features.Infrastructure.Events.Outbox.PostgresFeatureChangeOutboxRepository>();
        services.AddScoped<Honua.Core.Features.Infrastructure.Events.Outbox.IFeatureChangeOutboxRepository>(
            provider => provider.GetRequiredService<Honua.Db.Postgres.Features.Infrastructure.Events.Outbox.PostgresFeatureChangeOutboxRepository>());
        services.AddScoped<Honua.Db.Postgres.Features.Infrastructure.Events.Outbox.IFeatureChangeOutboxWriter>(
            provider => provider.GetRequiredService<Honua.Db.Postgres.Features.Infrastructure.Events.Outbox.PostgresFeatureChangeOutboxRepository>());
        services.TryAddSingleton<Honua.Core.Features.Infrastructure.Events.Outbox.IOutboxCapabilityProvider,
            Honua.Db.Postgres.Features.Infrastructure.Events.Outbox.PostgresOutboxCapabilityProvider>();

        return services;
    }

    private static IServiceCollection AddLayerSourceChangeLog(this IServiceCollection services, string? schemaName)
        => services.AddScoped<ILayerSourceChangeLog>(provider =>
            new PostgresLayerSourceChangeLog(provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), schemaName));
}
