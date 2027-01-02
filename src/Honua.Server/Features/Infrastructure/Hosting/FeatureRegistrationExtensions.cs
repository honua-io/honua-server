// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Compliance;
using Honua.Core.Features.Metadata;
using Honua.Core.Features.Portal;
using Honua.Core.Features.Temporal;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Server.Features.Temporal;
using Honua.Db.Postgres.Features.Scene;
using Honua.Server.Features.Admin;
using Honua.ControlPlane;
using Honua.Ai.AnalysisContent;
using Honua.Server.Features.Capabilities;
using Honua.Server.Features.Routing;
using Honua.Infrastructure.Capabilities;
#if !HONUA_EXCLUDE_SCENE
using Honua.Infrastructure.Scene;
#endif
using Honua.Alerts;
using Honua.Server.Features.CloudDemo;
using Honua.Server.Features.DataEnrichment;
using Honua.Server.Features.Protocols.Cog;
using Honua.Server.Features.Protocols.Rasters;
using Honua.Server.Features.Protocols.Coverages.Multidimensional;
using Honua.Server.Features.Protocols.Zarr;
#if !HONUA_EXCLUDE_GEOSERVICES
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.GeometryService;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Protocols.GeoServices.Catalog;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.MapServer;
using Honua.Protocols.GeoServices.NAServer;
using Honua.Protocols.GeoServices.Sharing;
using Honua.Protocols.GeoServices.VectorTileServer;
using Honua.Protocols.GeoServices.VersionManagementServer;
using Honua.Server.Features.PrintingTools;
#endif
using Honua.Server.Features.Geocoding;
using Honua.Server.Features.Geoprocessing;
using Honua.Server.Features.Forms;
using Honua.Server.Features.Mobile.FieldCollection.Automations;
using Honua.Server.Features.Assets;
using Honua.Server.Features.Tasks;
using Honua.Server.Features.FieldWorkflows;
using Honua.Server.Features.FieldWorkflows.Export;
using Honua.Server.Features.FieldWorkflows.Review;
using Honua.Geoprocessing;
using Honua.Server.Features.Protocols.Grpc;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Styling;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.NlQuery;
using Honua.Plugins;
using Honua.Server.Features.Plugins;
using Microsoft.Extensions.DependencyInjection.Extensions;
#if !HONUA_EXCLUDE_ODATA
using Honua.Protocols.OData;
#endif
#if !HONUA_EXCLUDE_OGC_API
using Honua.Protocols.Ogc.Api.Coverages;
using Honua.Protocols.Ogc.Api.Edr;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Maps;
using Honua.Protocols.Ogc.Api.Processes;
using Honua.Protocols.Ogc.Api.Records;
using Honua.Protocols.Ogc.Api.Styles;
using Honua.Protocols.Ogc.Api.Tiles;
#endif
using Honua.Server.Features.Orchestration;
using Honua.PackageReview;
using Honua.Server.Features.Protocols.Tiles;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
#if !HONUA_EXCLUDE_OGC_CLASSIC
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wcs20;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wps20;
#endif
#if !HONUA_EXCLUDE_SCENE
using Honua.Protocols.Scene;
using Honua.Protocols.Scene.GeoVolumes;
using Honua.Protocols.Scene.I3s;
#endif
using Honua.Server.Features.Protocols.SpatialAnalytics;
using Honua.Server.Features.Protocols.Elevation;
#if !HONUA_EXCLUDE_SENSORTHINGS
using Honua.Protocols.SensorThings;
#endif
#if !HONUA_EXCLUDE_STAC
using Honua.Protocols.Stac;
#endif
using Honua.Server.Features.Protocols.Terrain;
using Honua.Server.Features.Reporting;
using Honua.Server.Features.Spec;
using Honua.Server.Features.StaticMap;
using Honua.Core.Features.Capabilities;

namespace Honua.Infrastructure.Hosting;

internal static class FeatureRegistrationExtensions
{
    public static IServiceCollection AddServerFeatures(
        this IServiceCollection services,
        IConfiguration configuration,
        string? hostEnvironmentName = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
#if HONUA_EXCLUDE_OGC_API
        _ = hostEnvironmentName;
#endif

#if !HONUA_EXCLUDE_GEOSERVICES
        services.AddFeatureServer();
        services.AddSingleton<Honua.Core.Features.Admin.Abstractions.ILayerServingRule, Honua.Server.Features.Admin.RelationshipIdServingRule>();
#endif
        // Plugin/extension SDK: registers IPluginEditPipeline (a no-op unless the
        // Enterprise plugin.sdk entitlement is active and plugins are compiled in) so the
        // FeatureServer edit path can depend on it unconditionally. Custom builds add plugins
        // via the AddHonuaPlugins(configuration, plugins => plugins.Add<...>()) overload.
        services.AddHonuaPlugins(configuration);
        services.AddCloudDemoServices(configuration);
        // Seed a default GPServer-capable service on a bare instance so the
        // geoprocessing facade is usable out of the box.
        services.AddGeoprocessingDefaultServiceSeeding(configuration);
        services.AddGeocoding(configuration);
        services.AddForms(configuration);
        services.AddFieldWorkflows();
        services.AddAssets();
        services.AddCogServices(configuration);
        services.AddZarrServices();
        services.AddTileExportRuntime();
#if !HONUA_EXCLUDE_GEOSERVICES
        services.AddImageServer(configuration);
        services.AddMapServer(configuration);
#endif
        services.TryAddSingleton<Honua.Infrastructure.Rendering.RasterRenderCapacityLimiter>();
#if !HONUA_EXCLUDE_OGC_API
        services.AddOgcCoverages();
        services.AddEdr();
        services.AddOgcFeatures(configuration);
        services.AddOgcMaps();
        services.AddOgcStyles();
        services.AddOgcProcesses(configuration, hostEnvironmentName);
#endif
#if !HONUA_EXCLUDE_OGC_CLASSIC
        services.AddWfs20(configuration);
        Honua.Server.Features.Protocols.Wfs20.WfsStoredQueryStoreRegistration.AddWfsStoredQueryStore(services);
        services.AddWps20(configuration);
        services.AddWcs20();
#endif
#if !HONUA_EXCLUDE_ODATA
        services.AddOData(configuration);
#endif
#if !HONUA_EXCLUDE_GEOSERVICES
        services.AddGeometryService();
#endif
#if !HONUA_EXCLUDE_GRPC
        services.AddHonuaGrpc(configuration);
#endif
        services.AddObservability(configuration);
        // Alert health and streaming abstractions are shared by always-on operations
        // surfaces. AlertOptions keeps the workers dormant when alerting is disabled;
        // only the geofence-specific HTTP surfaces are lifecycle-gated below.
        services.AddAlerts(configuration);
        services.AddFieldCollectionAutomations(configuration);
        services.AddNlQuery(configuration);
#if !HONUA_EXCLUDE_STAC
        services.AddStac();
#endif
#if !HONUA_EXCLUDE_SENSORTHINGS
        services.AddSensorThings();
#endif
        services.AddStaticMap();
        services.AddTerrain();
        var sceneCatalogEnabled = CapabilityFlagOptions.IsExperimentalEnabled(configuration, "scene.catalog");
        var scene3dTilesEnabled = CapabilityFlagOptions.IsExperimentalEnabled(configuration, "serve.3d-tiles-scene");
        var sceneI3sEnabled = CapabilityFlagOptions.IsExperimentalEnabled(configuration, "serve.i3s-scene");
        var sceneBimEnabled = CapabilityFlagOptions.IsExperimentalEnabled(configuration, "scene.bim-ingest");
        var scenePointCloudEnabled = CapabilityFlagOptions.IsExperimentalEnabled(configuration, "scene.pointcloud-ingest");
        var sceneRegistryRequired = sceneCatalogEnabled || scene3dTilesEnabled || sceneI3sEnabled || sceneBimEnabled
            || scenePointCloudEnabled
            || CapabilityFlagOptions.IsExperimentalEnabled(configuration, "serve.3d-geovolumes");
#if !HONUA_EXCLUDE_SCENE
        if (sceneRegistryRequired)
        {
            services.AddScene(configuration);
            services.AddPostgresSceneRegistry(configuration);
        }
        // Read-through local materialization cache for hosted scene assets so a
        // scene published on one node is servable from any node (ADR-0060).
        if (scene3dTilesEnabled || sceneI3sEnabled)
        {
            services.AddSceneAssetHydration();
        }

        services.AddSceneGeneration(configuration, scene3dTilesEnabled, sceneBimEnabled, scenePointCloudEnabled);
#else
        if (sceneRegistryRequired)
        {
            services.AddPostgresSceneRegistry(configuration);
        }
#endif
        services.AddElevation();
#if !HONUA_EXCLUDE_GEOSERVICES
        services.AddPrintingTools();
#endif
        services.AddGeoprocessing(configuration);
        // Routing subsystem: selects pgRouting or the mock provider via
        // Routing:Provider. The GeoServices NAServer adapter consumes IRoutingProvider.
        Honua.Routing.Features.Routing.ServiceCollectionExtensions.AddRouting(services, configuration);
        // Job-orchestration substrate (queue + log store) used by AddGeoprocessing.
        // Lives in Honua.Server because it composes a Share-export terminal callback
        // that depends on Honua.Server.Features.Admin.Share — out of reach for the
        // carved Honua.Geoprocessing assembly.
        services.AddJobOrchestration();
        // In-process job worker: the hosted service that claims queued jobs, dispatches
        // them to the registered IJobExecutor (the GPServer/Processes execution path), and
        // writes terminal status. AddJobWorker self-gates on IJobQueue being registered,
        // which AddJobOrchestration does whenever the job store is.
        services.AddJobWorker(configuration);
        // Durable isolated shadow-topology rebuild worker + self-healing reconciler.
        // Self-gates on the routing rebuild store (Postgres-only) and the
        // execution-job store both being registered above.
        Honua.Server.Features.Admin.Routing.NetworkTopologyRebuildServiceCollectionExtensions.AddNetworkTopologyRebuildJobs(services, configuration);
        services.AddAnalysisContent(configuration);
        services.AddTemporalHistory();
        services.AddSingleton<ITemporalRollbackAnnouncer, TemporalRollbackAnnouncer>();
        services.AddAnalysisReporting(configuration);
        services.AddCapabilityManifest(configuration);
        // Register the capability-gate OpenAPI document transformer into the
        // AddOpenApi pipeline so operations gated on a disabled-experimental
        // capability are pruned from the generated OpenAPI document, keeping the
        // published contract in agreement with the runtime gate. Has no effect
        // unless an experimental capability is off by default. Depends on the
        // ICapabilityRegistry registered by AddCapabilityManifest above.
        services.AddCapabilityGatedOpenApi();
        services.AddPackageReview();
#if !HONUA_EXCLUDE_MCP
        services.AddMcpDataAccessSurface(configuration);
#endif
        services.AddSpatialAnalytics();
        services.AddDataEnrichment(configuration);
        services.AddSpec(configuration);
        services.AddEnhancedAdminServices();
        services.AddMetadataReleaseServices();
        // RBAC-aware GSR Portal item projector consumed by the Portal/Sharing
        // REST read surface.
        services.AddPortalItemProjection();
        services.AddCompliance(configuration);
        services.AddOrchestration();
        services.AddPMTilesProxy();

#if !HONUA_EXCLUDE_MCP
        // Promotion resources require their canonical stores. Ordinary service
        // publication reads its persisted metadata graph independently of promotion.
        if (services.Any(d => d.ServiceType == typeof(Honua.Core.Features.Publishing.Abstractions.IPublishedServiceStore))
            && services.Any(d => d.ServiceType == typeof(Honua.Core.Features.Deployment.Abstractions.IDeploymentStore)))
        {
            services.AddMcpPromotionSurface();
        }
        else if (services.Any(d => d.ServiceType == typeof(Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider)))
        {
            services.AddMcpCatalogPublicationSurface();
        }
#endif

        return services;
    }

    private static IServiceCollection AddPMTilesProxy(this IServiceCollection services)
    {
        services.AddSingleton<PMTilesProxyService>();
        services.AddSingleton<Honua.Server.Features.Infrastructure.FileStorage.ArtifactByteReader>();
        services.AddScoped<Honua.Server.Features.Admin.Exports.ExportReader>();
        services.AddScoped(provider => new Honua.Server.Features.Admin.Exports.ExportCatalog(
            new Honua.Server.Features.Admin.Exports.ExportCatalogDependencies
            {
                Storage = provider.GetRequiredService<Honua.Core.Features.Infrastructure.Abstractions.ICloudFileStorage>(),
                Options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Honua.Core.Features.Infrastructure.Domain.CloudStorageOptions>>(),
                Jobs = provider.GetRequiredService<Honua.Server.Features.Admin.TileOperations.ITileCacheJobService>(),
                PublicRevocation = provider.GetService<Honua.Server.Features.Admin.Exports.PublicExportRevocationService>(),
                PublicState = provider.GetService<Honua.Server.Features.Admin.Exports.IPublicExportStateStore>(),
                Logger = provider.GetService<Microsoft.Extensions.Logging.ILogger<Honua.Server.Features.Admin.Exports.ExportCatalog>>()
            }));
        services.AddScoped<Honua.Server.Features.Protocols.Rasters.CogArtifacts.CogArtifactService>();
        // Lets a protocol assembly advertise a published COG without referencing the
        // server: Honua.Server references the protocols, never the reverse, so STAC
        // could otherwise only ever offer the GeoJSON representation of a layer whose
        // raster is published and range-readable.
        services.AddScoped<Honua.Core.Abstractions.Features.Rasters.Abstractions.ICogArtifactLocator,
            Honua.Server.Features.Protocols.Rasters.CogArtifacts.CogArtifactLocator>();
        return services;
    }

    public static IEndpointRouteBuilder MapServerFeatureEndpoints(
        this IEndpointRouteBuilder endpoints,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var lifecycleConfiguration = endpoints.ServiceProvider.GetRequiredService<IConfiguration>();
        var plane = surfacePlane ?? ServerSurfacePlaneSelection.Resolve(lifecycleConfiguration);
        var enabledProtocols = ProtocolProfile.ResolveEnabledModules(lifecycleConfiguration);

        MapCoreFeatureEndpoints(endpoints, plane);
        MapGeoServicesProtocolEndpoints(endpoints, enabledProtocols, plane);
        if (plane.IncludesPublic)
        {
            MapOgcApiProtocolEndpoints(endpoints, enabledProtocols);
            MapClassicAndCatalogProtocolEndpoints(endpoints, enabledProtocols, lifecycleConfiguration);
        }

        MapOptionalPlaneFeatureEndpoints(endpoints, enabledProtocols, plane);
        return endpoints;
    }

    private static void MapOptionalPlaneFeatureEndpoints(
        IEndpointRouteBuilder endpoints,
        IReadOnlySet<string> enabledProtocols,
        ServerSurfacePlaneSelection plane)
    {
#if !HONUA_EXCLUDE_SCENE
        if (enabledProtocols.Contains("scene"))
        {
            var configuration = endpoints.ServiceProvider.GetRequiredService<IConfiguration>();
            MapSceneProtocolEndpoints(endpoints, configuration, plane);
            MapSceneIngestProtocolEndpoints(endpoints, configuration, plane);
        }
#endif
#if !HONUA_EXCLUDE_MCP
        var mcpEnabled = plane.IncludesAdmin
            && enabledProtocols.Contains("mcp")
            && (endpoints.ServiceProvider.GetService<Microsoft.Extensions.Options.IOptions<McpOptions>>()?.Value.Enabled ?? true);
        if (mcpEnabled)
        {
            endpoints.MapMcpDataAccessSurface();
        }
#endif
        if (plane.IncludesAdmin)
        {
            endpoints.MapSpecEndpoints();
        }
        if (plane.IncludesPublic)
        {
            // Plugin-contributed REST routes (ICustomEndpoint). A no-op unless a custom build
            // compiled in a plugin that contributes endpoints; gated per request behind the Enterprise
            // plugin.sdk entitlement and the operator kill-switch.
            endpoints.MapHonuaPluginEndpoints();
        }
    }

    private static void MapCoreFeatureEndpoints(
        IEndpointRouteBuilder endpoints,
        ServerSurfacePlaneSelection plane)
    {
        if (plane.IncludesPublic)
        {
            MapCorePublicFeatureEndpoints(endpoints);
        }

        if (plane.IncludesAdmin)
        {
            MapCoreAdminFeatureEndpoints(endpoints);
        }

        endpoints.MapCogEndpoints(plane);
        endpoints.MapZarrEndpoints(plane);
        endpoints.MapMultidimensionalCoverageEndpoints(plane);
        Honua.Server.Features.Protocols.Rasters.CogArtifacts.CogArtifactEndpoints.MapCogArtifactEndpoints(endpoints, plane);
        endpoints.MapDataEnrichmentEndpoints(plane);
        endpoints.MapCapabilityManifestEndpoints();
    }

    private static void MapCorePublicFeatureEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapCloudDemoEndpoints();
        endpoints.MapWorkTaskEndpoints();
        endpoints.MapTileJsonEndpoints();
        endpoints.MapRasterColormapEndpoints();
        endpoints.MapTerrainEndpoints();
        endpoints.MapTravelTimeAreaEndpoints();
        endpoints.MapElevationEndpoints();
        endpoints.MapSceneAnalysisEndpoints();
        endpoints.MapVisibilityAnalysisEndpoints();
        endpoints.MapPMTilesProxyEndpoints();
        endpoints.MapStyleEndpoints();
        endpoints.MapGeoprocessingOutputArtifactEndpoints();
        endpoints.MapStaticMapEndpoints();
        endpoints.MapFormPackageRuntimeEndpoints();
        endpoints.MapTemporalHistoryEndpoints();
        endpoints.MapTemporalHistorySliceEndpoints();
    }

    private static void MapCoreAdminFeatureEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapFormPackageEndpoints();
        endpoints.MapFieldReviewEndpoints();
        endpoints.MapAssetProfileEndpoints();
        endpoints.MapWorkProgrammeEndpoints();
        endpoints.MapFieldExportEndpoints();
        endpoints.MapNetworkDatasetAdminEndpoints();
        endpoints.MapNetworkTopologyEditAdminEndpoints();
        Honua.Server.Features.Admin.Routing.NetworkTopologyRebuildAdminEndpoints.MapNetworkTopologyRebuildAdminEndpoints(endpoints);
        Honua.Server.Features.Admin.Routing.NetworkTopologyPromotionAdminEndpoints.MapNetworkTopologyPromotionAdminEndpoints(endpoints);
        endpoints.MapAnalysisContentEndpoints();
        endpoints.MapAnalysisReporting();
    }

    private static void MapGeoServicesProtocolEndpoints(
        IEndpointRouteBuilder endpoints,
        IReadOnlySet<string> enabledProtocols,
        ServerSurfacePlaneSelection plane)
    {
#if !HONUA_EXCLUDE_GEOSERVICES
        if (!enabledProtocols.Contains("geoservices"))
        {
            return;
        }

        if (plane.IncludesPublic)
        {
            endpoints.MapFeatureServerEndpoints();
            endpoints.MapVersionManagementServerEndpoints();
            endpoints.MapGeocodingEndpoints();
            endpoints.MapGeoservicesCatalogEndpoints();
            endpoints.MapSharingRestEndpoints();
            endpoints.MapImageServerEndpoints();
            endpoints.MapMapServerEndpoints();
            endpoints.MapVectorTileServerEndpoints();
            endpoints.MapAttachmentEndpoints();
            endpoints.MapGeometryServiceEndpoints();
            endpoints.MapNAServerEndpoints();
            endpoints.MapPrintingToolsEndpoints();
            endpoints.MapSpatialAnalyticsRestEndpoints();
            endpoints.MapGPServerEndpoints();
        }

        if (plane.IncludesAdmin)
        {
            endpoints.MapGeoServicesServerAdminEndpoints();
        }
#else
        _ = endpoints;
        _ = enabledProtocols;
        _ = plane;
#endif
    }

    private static void MapOgcApiProtocolEndpoints(
        IEndpointRouteBuilder endpoints,
        IReadOnlySet<string> enabledProtocols)
    {
#if !HONUA_EXCLUDE_OGC_API
        if (!enabledProtocols.Contains("ogc-api"))
        {
            return;
        }

        endpoints.MapOgcCoveragesEndpoints();
        endpoints.MapEdrEndpoints();
        endpoints.MapOgcFeaturesEndpoints();
        endpoints.MapOgcMapsEndpoints();
        endpoints.MapOgcStylesEndpoints();
        endpoints.MapOgcProcessesEndpoints();
        endpoints.MapOgcRecordsEndpoints();
        endpoints.MapOgcTilesEndpoints();
#if !HONUA_EXCLUDE_GEOSERVICES
        endpoints.MapSpatialAnalyticsOgcEndpoints();
#endif
#else
        _ = endpoints;
        _ = enabledProtocols;
#endif
    }

    private static void MapClassicAndCatalogProtocolEndpoints(
        IEndpointRouteBuilder endpoints,
        IReadOnlySet<string> enabledProtocols,
        IConfiguration configuration)
    {
#if !HONUA_EXCLUDE_OGC_CLASSIC
        if (enabledProtocols.Contains("ogc-classic"))
        {
            endpoints.MapOgcClassicEndpoints();
            endpoints.MapWfs20Endpoints();
            endpoints.MapWcs20Endpoints();
        }
#endif
#if !HONUA_EXCLUDE_ODATA
        if (enabledProtocols.Contains("odata"))
        {
            endpoints.MapODataSurface();
        }
#endif
#if !HONUA_EXCLUDE_STAC
        if (enabledProtocols.Contains("stac"))
        {
            endpoints.MapStacEndpoints();
        }
#endif
#if !HONUA_EXCLUDE_SENSORTHINGS
        if (enabledProtocols.Contains("sensorthings"))
        {
            endpoints.MapSensorThingsEndpoints();
        }
#endif
        _ = configuration;
#if HONUA_EXCLUDE_OGC_CLASSIC && HONUA_EXCLUDE_ODATA && HONUA_EXCLUDE_STAC && HONUA_EXCLUDE_SENSORTHINGS
        _ = endpoints;
        _ = enabledProtocols;
#endif
    }

#if !HONUA_EXCLUDE_SCENE
    private static void MapSceneProtocolEndpoints(
        IEndpointRouteBuilder endpoints,
        IConfiguration configuration,
        ServerSurfacePlaneSelection plane)
    {
        if (CapabilityFlagOptions.IsExperimentalEnabled(configuration, "scene.catalog"))
        {
            if (plane.IncludesPublic)
            {
                endpoints.MapSceneDiscoveryEndpoints();
            }
            if (plane.IncludesAdmin)
            {
                endpoints.MapSceneDatasetEndpoints();
            }
        }
        if (CapabilityFlagOptions.IsExperimentalEnabled(configuration, "serve.3d-tiles-scene"))
        {
            if (plane.IncludesPublic)
            {
                endpoints.MapSceneEndpoints();
            }
            if (plane.IncludesAdmin)
            {
                endpoints.MapSceneGenerationEndpoints();
                endpoints.MapSceneIngestEndpoints();
            }
        }
        if (plane.IncludesPublic)
        {
            MapSceneIndexEndpoints(endpoints, configuration);
        }
        if (plane.IncludesAdmin)
        {
            endpoints.MapSceneWorkflowEndpoints();
        }
    }

    private static void MapSceneIndexEndpoints(IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        if (CapabilityFlagOptions.IsExperimentalEnabled(configuration, "serve.i3s-scene"))
        {
            endpoints.MapI3sSceneServerEndpoints();
        }
        if (CapabilityFlagOptions.IsExperimentalEnabled(configuration, "serve.3d-geovolumes"))
        {
            endpoints.MapGeoVolumesEndpoints();
        }
    }

    private static void MapSceneIngestProtocolEndpoints(
        IEndpointRouteBuilder endpoints,
        IConfiguration configuration,
        ServerSurfacePlaneSelection plane)
    {
        if (!plane.IncludesAdmin)
        {
            return;
        }
        if (CapabilityFlagOptions.IsExperimentalEnabled(configuration, "scene.bim-ingest"))
        {
            endpoints.MapSceneBimIngestEndpoints();
        }
        if (CapabilityFlagOptions.IsExperimentalEnabled(configuration, "scene.pointcloud-ingest"))
        {
            endpoints.MapScenePointCloudIngestEndpoints();
        }
    }
#endif

    // Calling module discovery and the direct feature registration registers the same services twice, so a host must pick one.
    public static IServiceCollection AddDiscoveredProtocolModules(
        this IServiceCollection services,
        Microsoft.Extensions.Configuration.IConfiguration configuration,
        IReadOnlyCollection<string>? enabledNames = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        foreach (var module in DiscoverProtocolModules(enabledNames))
        {
            module.ConfigureServices(services, configuration);
        }

        return services;
    }

    public static IEndpointRouteBuilder MapDiscoveredProtocolModules(
        this IEndpointRouteBuilder endpoints,
        IReadOnlyCollection<string>? enabledNames = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        foreach (var module in DiscoverProtocolModules(enabledNames))
        {
            module.MapEndpoints(endpoints);
        }

        return endpoints;
    }

    private static IEnumerable<IHonuaProtocolModule> DiscoverProtocolModules(
        IReadOnlyCollection<string>? enabledNames)
    {
        foreach (var module in BuiltInProtocolModules)
        {
            if (enabledNames is { Count: > 0 } && !enabledNames.Contains(module.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            yield return module;
        }
    }

    // AOT-safe registry of built-in protocol modules. PublishAot=true on
    // Honua.Server flags reflection-based type discovery + Activator.CreateInstance
    // with IL2070 / IL2072 (no DynamicallyAccessedMembers annotation); maintaining
    // an explicit list keeps the trim analyzer happy and surfaces module-add
    // / module-remove in code review. Protocol-module assemblies extracted in
    // Phase 1 follow-ups will append their new()-able module here.
    // AddServerFeatures remains the canonical registration. Do not also call
    // AddDiscoveredProtocolModules from that path.
    private static readonly IReadOnlyList<IHonuaProtocolModule> BuiltInProtocolModules = new IHonuaProtocolModule[]
    {
#if !HONUA_EXCLUDE_ODATA
        new Modules.ODataProtocolModule(),
#endif
#if !HONUA_EXCLUDE_OGC_API
        new Modules.OgcApiProtocolModule(),
#endif
#if !HONUA_EXCLUDE_OGC_CLASSIC
        new Modules.OgcClassicProtocolModule(),
#endif
#if !HONUA_EXCLUDE_GEOSERVICES
        new Modules.GeoServicesProtocolModule(),
#endif
    };
}
