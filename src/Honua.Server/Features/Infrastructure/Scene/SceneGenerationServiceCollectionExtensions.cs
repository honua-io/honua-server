// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Scene;
using Honua.Server.Features.Admin.Scene;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Scene;

internal static class SceneGenerationServiceCollectionExtensions
{
    public static IServiceCollection AddSceneGeneration(
        this IServiceCollection services,
        IConfiguration configuration,
        bool scene3dTilesEnabled,
        bool sceneBimEnabled,
        bool scenePointCloudEnabled)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!UsesPostgresProvider(configuration))
        {
            return services;
        }

        if (!scene3dTilesEnabled && !sceneBimEnabled && !scenePointCloudEnabled)
        {
            return services;
        }

        services.AddOptions<SceneGenerationServerOptions>()
            .Bind(configuration.GetSection(SceneGenerationServerOptions.SectionName))
            .Validate(
                options => options.Budgets.IsValid(),
                $"{SceneBudgetOptions.SectionName} limits must be positive, {nameof(SceneBudgetOptions.MaxPreparationDuration)} and {nameof(SceneBudgetOptions.MaxJobDuration)} from one second to one day, "
                + $"and {nameof(SceneBudgetOptions.MaxAdmittedJobs)} at least {nameof(SceneBudgetOptions.MaxRunningJobs)}.")
            .ValidateOnStart();

        services.TryAddScoped<ISceneFeatureSource>(sp => CreateSceneFeatureSource(sp, configuration));
        services.TryAddSingleton<SceneJobAdmissionControl>();
        services.TryAddScoped<SceneJobBudget>();
        services.TryAddSingleton(CreateSceneJobCoordinator);
        services.AddHostedService<SceneJobRecoveryHostedService>();
        services.AddHostedService<SceneUsageSampler>();
        services.AddHostedService(CreateStorageReclaimer);
        if (scene3dTilesEnabled)
        {
            services.TryAddScoped<SceneTilesPublishExecutor>();
            services.TryAddScoped<SceneTilesetArchiveImporter>();
            services.TryAddScoped<ModelScenePublishExecutor>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IPublishExecutor, SceneTilesPublishExecutor>());
        }

        // CityGML/BIM ingest path: registered alongside the feature-layer
        // executor so the Enterprise-gated admin ingest endpoint can resolve it.
        if (sceneBimEnabled)
        {
            services.TryAddScoped<CityGmlScenePublishExecutor>();
        }

        // LAS/LAZ/COPC point-cloud ingest path: registered alongside the
        // other scene executors so the Enterprise-gated admin point-cloud ingest
        // endpoint can resolve it.
        if (scenePointCloudEnabled)
        {
            services.TryAddScoped<PointCloudScenePublishExecutor>();
            services.TryAddScoped<CopcScenePublishExecutor>();
        }

        if (scenePointCloudEnabled)
        {
            // LAZ/COPC decompression + projected-CRS reprojection auto-dispatch:
            // bind the request principal only when point-cloud ingest is composed.
            services.Configure<PointCloudDecompressionOptions>(
                configuration.GetSection(PointCloudDecompressionOptions.SectionName));
            services.TryAddSingleton<IPointCloudDecompressorFactory, GeoprocessingPointCloudDecompressorFactory>();
        }

        return services;
    }

    private static PostgresSceneFeatureSource CreateSceneFeatureSource(
        IServiceProvider serviceProvider,
        IConfiguration configuration)
        => new(
            serviceProvider.GetRequiredService<IPrimaryDatabaseConnectionProvider>(),
            serviceProvider.GetRequiredService<ILogger<PostgresSceneFeatureSource>>(),
            serviceProvider.GetService<IFilterExpressionService>())
        {
            SchemaName = serviceProvider.GetService<ISchemaContext>()?.CurrentSchema ?? configuration["Database:Schema"],
            Router = serviceProvider.GetService<FeatureProviderQueryRouter>()
        };

    private static SceneJobCoordinator CreateSceneJobCoordinator(IServiceProvider serviceProvider)
        => new(new SceneJobCoordinatorDependencies
        {
            ScopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            Lifetime = serviceProvider.GetRequiredService<IHostApplicationLifetime>(),
            Admission = serviceProvider.GetRequiredService<SceneJobAdmissionControl>(),
            Logger = serviceProvider.GetRequiredService<ILogger<SceneJobCoordinator>>(),
            JobStore = serviceProvider.GetService<ISceneJobStore>(),
        });

    private static SceneStorageReclaimer CreateStorageReclaimer(IServiceProvider serviceProvider)
        => new(
            serviceProvider.GetRequiredService<ISceneJobLedger>(),
            serviceProvider.GetRequiredService<TimeProvider>(),
            serviceProvider.GetRequiredService<ILogger<SceneStorageReclaimer>>())
        {
            Storage = serviceProvider.GetService<ICloudFileStorage>(),
            GenerationOptions = serviceProvider.GetService<IOptions<SceneGenerationServerOptions>>(),
            HostEnvironment = serviceProvider.GetService<IHostEnvironment>(),
            ScopeFactory = serviceProvider.GetService<IServiceScopeFactory>(),
        };

    private static bool UsesPostgresProvider(IConfiguration configuration)
    {
        var provider = configuration.GetValue<string>("DataSource:Provider");
        return string.IsNullOrWhiteSpace(provider)
            || provider.Equals("postgres", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("postgresql", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("postgis", StringComparison.OrdinalIgnoreCase);
    }
}
