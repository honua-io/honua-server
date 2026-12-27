// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Tiles;
using Honua.FileStorage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Protocols.Cog;

internal static class CogServiceCollectionExtensions
{
    public static IServiceCollection AddCogServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Register the AOT-safe COG metadata reader
        services.AddSingleton<ICogMetadataReader, CogMetadataExtractor>();

        // Bind the catalog raster-source guardrails (decoded-size ceiling). The resolver
        // enforces the ceiling from its own ETag-pinned bounded header probe.
        services.Configure<CatalogRasterSourceOptions>(
            configuration.GetSection(CatalogRasterSourceOptions.SectionName));

        ConfigureDynamicTiling(services, configuration);

        // Register the tile resolver and public tile endpoint orchestration service
        AddCogTileServing(services);

        // Register the geoprocessing raster-source resolver so native
        // raster/surface processes can source a registered catalog raster by
        // layerId/rasterId. Singleton (the GP submit service is a singleton); it
        // opens a per-call scope to reach the scoped COG store and fails cleanly
        // when no store is configured.
        services.TryAddSingleton<IGeoprocessingRasterSourceResolver, CatalogRasterSourceResolver>();

        // Register range readers based on available provider configurations.
#if !HONUA_EXCLUDE_AWS
        services.AddAwsCloudRangeReader(configuration);
#endif
#if !HONUA_EXCLUDE_AZURE
        services.AddAzureCloudRangeReader(configuration);
#endif

        return services;
    }

    private static void ConfigureDynamicTiling(IServiceCollection services, IConfiguration configuration)
        => services.AddOptions<RasterDynamicTilingOptions>()
            .Configure(options =>
            {
                configuration.GetSection(RasterDynamicTilingOptions.SectionName).Bind(options);
                var failures = new List<string>();
                options.Validate(failures);
                if (failures.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Invalid raster dynamic tiling configuration:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
                }
            })
            .ValidateOnStart();

    private static void AddCogReprojection(IServiceCollection services)
    {
        services.AddSingleton<CogControlGridCache>();
        services.AddScoped(sp => new CogControlGridTransformer(
            sp.GetService<ICoordinateTransformService>(),
            sp.GetRequiredService<CogControlGridCache>().Entries));
        services.AddScoped<ICogFootprintTransformer>(static sp => sp.GetRequiredService<CogControlGridTransformer>());
        services.AddScoped<ICogWarpedReader>(sp => new CogWarpedTileReader(
            sp.GetServices<ICloudRangeReader>(),
            sp.GetRequiredService<ITileMatrixSetRegistry>(),
            sp.GetRequiredService<CogControlGridTransformer>(),
            sp.GetRequiredService<IOptions<RasterDynamicTilingOptions>>()));
    }

    private static void AddCogTileServing(IServiceCollection services)
    {
        services.TryAddSingleton<RuntimeProfileAvailability>();
        services.AddSingleton<NativeGeoprocessingWorkers>();
        services.AddSingleton(sp => new CogUnsupportedProblemWriter(sp.GetRequiredService<NativeGeoprocessingWorkers>()));
        services.AddScoped(sp => new CogRegistrationSourceCheck(
            sp.GetServices<ICloudRangeReader>(),
            sp.GetRequiredService<ICogMetadataReader>(),
            sp.GetRequiredService<ILogger<CogRegistrationSourceCheck>>()));
        AddCogReprojection(services);
        services.AddScoped(sp => new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = sp.GetServices<ICloudRangeReader>(),
            MetadataReader = sp.GetRequiredService<ICogMetadataReader>(),
            CogStore = sp.GetRequiredService<ICogStore>(),
            Cache = sp.GetRequiredService<IMemoryCache>(),
            Logger = sp.GetRequiredService<ILogger<CogTileResolver>>(),
            LicenseEntitlementService = sp.GetService<ILicenseEntitlementService>(),
            AdmissionPolicy = sp.GetService<IRasterAdmissionPolicy>(),
            NativeWorkers = sp.GetRequiredService<NativeGeoprocessingWorkers>(),
            WarpedReader = sp.GetRequiredService<ICogWarpedReader>(),
            TileMatrixSets = sp.GetRequiredService<ITileMatrixSetRegistry>(),
            Footprints = sp.GetRequiredService<ICogFootprintTransformer>(),
            TenantContext = sp.GetService<ITenantContext>(),
            SchemaContext = sp.GetService<ISchemaContext>()
        }));
        services.AddScoped<ICogTileResolver>(sp => sp.GetRequiredService<CogTileResolver>());
        services.AddScoped(sp => new CogTileEndpointService(new CogTileEndpointDependencies
        {
            Store = sp.GetRequiredService<ICogStore>(),
            Resolver = sp.GetRequiredService<CogTileResolver>(),
            GraphProvider = sp.GetRequiredService<IMetadataV2GraphProvider>(),
            LayerAccessAuthorizer = sp.GetRequiredService<ILayerAccessAuthorizer>(),
            ProblemWriter = sp.GetRequiredService<CogUnsupportedProblemWriter>(),
            TileMatrixSets = sp.GetRequiredService<ITileMatrixSetRegistry>(),
            LicenseEntitlementService = sp.GetService<ILicenseEntitlementService>()
        }));
    }
}
