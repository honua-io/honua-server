// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPostgresRasterStore(this IServiceCollection services, string? schemaName = null)
    {
        // Register the main raster store implementation
        services.AddScoped<IRasterStore>(provider =>
            new PostgresRasterStore(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ILogger<PostgresRasterStore>>(),
                provider.GetRequiredService<IDatabaseSchemaGuard>(),
                schemaName,
                provider.GetService<IOptions<PostgresRasterStatisticsOptions>>()?.Value)
            {
                FeatureSchemaName = provider.GetService<ISchemaContext>()?.CurrentSchema ?? schemaName
            });

        services.AddScoped<IRasterStorageAvailability>(provider =>
            new PostgresRasterStorageAvailability(provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>()));

        // Register the map renderer implementation
        services.AddScoped<IRasterMapRenderer>(provider =>
            new PostgresRasterMapRenderer(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ILogger<PostgresRasterMapRenderer>>(),
                schemaName));

        // Register raster import service
        services.AddScoped<IRasterImportService>(provider =>
            new PostgresRasterImportService(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ICrsDetectionService>(),
                provider.GetRequiredService<ILogger<PostgresRasterImportService>>(),
                provider.GetRequiredService<IDatabaseSchemaGuard>(),
                schemaName));

        AddStagedRasterLoader(services, schemaName);

        // Register COG catalog store (cloud_raster_catalog is resident in honua regardless of Database:Schema)
        services.AddScoped<ICogStore>(provider =>
            new PostgresCogStore(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ILogger<PostgresCogStore>>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        // Register multidimensional coverage catalog store (multidim_coverage_catalog is resident in honua)
        services.AddScoped<IMultidimensionalCoverageStore>(provider =>
            new PostgresMultidimensionalCoverageStore(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ILogger<PostgresMultidimensionalCoverageStore>>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        AddPostgresZarrStore(services, schemaName);

        // Register surface-analysis service
        services.AddScoped<ISurfaceAnalysisService>(provider =>
            new PostgresSurfaceAnalysisService(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ILogger<PostgresSurfaceAnalysisService>>(),
                schemaName));

        services.AddScoped<ITerrainTileService>(provider =>
            new PostgresTerrainTileService(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ICrsRegistry>(),
                provider.GetRequiredService<IRasterStore>(),
                provider.GetRequiredService<ILogger<PostgresTerrainTileService>>(),
                schemaName));

        services.AddScoped<IElevationService>(provider =>
            new PostgresElevationService(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<ICrsRegistry>(),
                provider.GetRequiredService<IRasterStore>(),
                provider.GetRequiredService<ILogger<PostgresElevationService>>(),
                schemaName));

        return services;
    }

    private static void AddPostgresZarrStore(IServiceCollection services, string? schemaName)
    {
        services.AddSingleton<IZarrStore>(provider =>
        {
            var logger = provider.GetRequiredService<ILogger<PostgresZarrStore>>();
            PostgresRasterLog.ZarrStoreSelected(logger, nameof(PostgresZarrStore));
            return new PostgresZarrStore(
                provider.GetRequiredService<NpgsqlDataSource>(),
                logger,
                schemaName);
        });
    }

    private static void AddStagedRasterLoader(IServiceCollection services, string? schemaName)
    {
        services.AddScoped<IStagedRasterPostgisLoader>(provider =>
            new PostgresStagedRasterLoader(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<IDatabaseSchemaGuard>(),
                provider.GetRequiredService<ILogger<PostgresStagedRasterLoader>>())
            {
                CloudRangeReaders = provider.GetServices<ICloudRangeReader>().ToArray(),
                SchemaName = schemaName,
            });
    }
}
