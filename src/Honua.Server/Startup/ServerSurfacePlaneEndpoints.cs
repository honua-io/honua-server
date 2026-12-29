// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.Capabilities;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;
using Honua.Import.TileCachePackage;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Extensions;
using Honua.Infrastructure.Grpc;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.Security;
using Honua.Io.Export;
using Honua.Migration;
using Honua.PackageReview;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.EmbedGovernance;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Federation;
using Honua.Server.Features.Admin.Jobs;
using Honua.Server.Features.Admin.OperateFixtures;
using Honua.Server.Features.Admin.Share;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.AgentWorkspace;
using Honua.Server.Features.Catalog;
using Honua.Server.Features.Collaboration;
using Honua.Server.Features.Console;
using Honua.Server.Features.Console.Publications;
using Honua.Server.Features.Geoprocessing.CustomCode;
using Honua.Server.Features.HealthCheck;
using Honua.Server.Features.Identity;
using Honua.Server.Features.Identity.Saml;
using Honua.Server.Features.Identity.Scim;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.Server.Features.Mobile.Auth;
using Honua.Server.Features.Mobile.Diagnostics;
using Honua.Server.Features.Mobile.FieldCollection;
using Honua.Server.Features.Mobile.ScopedChangeFeed;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Operations.Status;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming;
using Honua.Server.Features.Streaming.Conformance;
using Honua.Server.Features.WorkflowPackages;
using Honua.ServiceDefaults;

namespace Honua.Server.Startup;

internal sealed class ServerSurfaceRouteOptions
{
    public required ServerSurfacePlaneSelection SurfacePlane { get; init; }

    public required IReadOnlySet<string> EnabledProtocols { get; init; }

    public bool GrpcSurfaceEnabled { get; init; }

    public bool OfflineSyncEnabled { get; init; }
}

internal static class ServerSurfacePlaneEndpoints
{
    public static void MapHonuaSurfaceEndpoints(
        this WebApplication app,
        ServerSurfaceRouteOptions options)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);

        var surfacePlane = options.SurfacePlane;
        MapSharedInfrastructureEndpoints(app, surfacePlane);

        if (surfacePlane.IncludesPublic)
        {
            MapPublicSurfaceEndpoints(app);
        }

        if (surfacePlane.IncludesAdmin)
        {
            MapAdminSurfaceEndpoints(app, options);
        }

        app.MapFeatureStreamEndpoints(surfacePlane);
        app.MapServerFeatureEndpoints(surfacePlane);
        app.MapTileCachePackageEndpoints(surfacePlane);
        MapGrpcSurfaceEndpoints(app, options);
    }

    private static void MapSharedInfrastructureEndpoints(
        WebApplication app,
        ServerSurfacePlaneSelection surfacePlane)
    {
        if (!surfacePlane.IncludesAdmin)
        {
            ContractVersionsStartupCheck.Validate(
                ComponentVersionsDeclaration.Embedded.ContractVersions,
                ServedContractVersions.Current,
                ProtocolProfile.ExcludedContractNames);
            ContractVersionsStartupCheck.ValidateApprovalSchemas(
                ComponentVersionsDeclaration.Embedded.SchemaVersions);
        }

        app.MapHealthEndpoints(surfacePlane);
        if (surfacePlane.IncludesAdmin)
        {
            MapMetricsScrapeEndpoint(app);
        }
        app.MapCspViolationReportEndpoint();
    }

    internal static void MapMetricsScrapeEndpoint(WebApplication app)
        => app.MapPrometheusEndpoint(endpoint =>
            endpoint.WithMetadata(TenantIndependentControlPlaneMetadata.Instance, FixedRouteTemplateMetadata.MetricsPath));

    private static void MapPublicSurfaceEndpoints(WebApplication app)
    {
        app.MapMobileAuthEndpoints();
        app.MapConsoleOpenDataPublicEndpoints();
        app.MapPublicCatalogEndpoints();
        PublishedRouteEndpoints.MapPublishedRouteEndpoints(app);
        EmbedPolicyEndpoints.MapEmbedPolicyEndpoints(app);
        app.MapRealtimeNotificationEndpoints();
        app.MapTemporaryFileEndpoints();
        app.MapCollaborationEndpoints();
        app.MapExportReadEndpoints();
    }

    private static void MapAdminSurfaceEndpoints(WebApplication app, ServerSurfaceRouteOptions options)
    {
        MapAdminAuthAndIdentityEndpoints(app);
        MapAdminControlAndReleaseEndpoints(app);
        MapAdminLayerAndPlatformEndpoints(app, options);
        MapAdminConsoleAndWorkspaceEndpoints(app);
        MapAdminObservabilityAndMonitoringEndpoints(app, options);
        MapAdminImportAndTileEndpoints(app);
    }

    private static void MapAdminAuthAndIdentityEndpoints(WebApplication app)
    {
        app.MapAdminAuthEndpoints();
        app.MapScimEndpoints();
        app.MapSamlEndpoints();
        app.MapIdentityAdminEndpoints();
        app.MapOidcProviderEndpoints();
        app.MapUserManagementEndpoints();
        app.MapRoleEndpoints();
        app.MapRlsPolicyEndpoints();
        app.MapFieldMaskPolicyEndpoints();
        app.MapAdminApiKeyEndpoints();
        app.MapOAuthClientEndpoints();
        app.MapClientCertificateAdminEndpoints();
    }

    private static void MapAdminControlAndReleaseEndpoints(WebApplication app)
    {
        app.MapAdminEndpoints();
        app.MapAdminInfoEndpoints();
        app.MapCapabilitiesOmissionsAdminEndpoints();
        app.MapExternalServiceDiscoveryEndpoints();
        app.MapConfigurationDiscoveryEndpoints();
        app.MapLayerPublishingEndpoints();
        app.MapLayerDeletionEndpoints();
        app.MapImportedTableDeletionEndpoints();
        app.MapServiceSettingsEndpoints();
        app.MapLayerProtocolEndpoints();
        app.MapFolderEndpoints();
        app.MapCatalogSearchEndpoints();
        app.MapMetadataReleaseEndpoints();
        app.MapMetadataReleaseOperationEndpoints();
        app.MapMetadataReleaseControlEndpoints();
        app.MapCoordinatedReleaseControlEndpoints();
        app.MapScheduledTickEndpoints(app.Configuration);
        app.MapMetadataPrevalidationEndpoints();
        app.MapDeployControlEndpoints();
        app.MapGpProcessReleaseEndpoints();
        app.MapGpProcessReleaseJobEndpoints();
        CustomCodeArtifactEndpoints.MapCustomCodeArtifactEndpoints(app);
        CustomCodeCapabilityRedemptionEndpoints.MapCustomCodeCapabilityRedemptionEndpoints(app);
        app.MapControlPlaneEventEndpoints();
        app.MapControlPlaneLambdaEventEndpoint(app.Configuration);
        app.MapProposalEndpoints();
    }

    private static void MapAdminLayerAndPlatformEndpoints(WebApplication app, ServerSurfaceRouteOptions options)
    {
        app.MapAdminLayerStyleEndpoints();
        app.MapAdminLayerFieldConfigurationEndpoints();
        app.MapAdminLayerAuthoringEndpoints();
        app.MapAdminDiscoveryMetadataEndpoints();
        app.MapAdminLayerFilterConfigurationEndpoints();
        app.MapPublicationFilterAdminEndpoints();
        if (options.OfflineSyncEnabled)
        {
            app.MapReplicaManagementEndpoints();
        }
        app.MapAdminLayerValidationEndpoints();
        app.MapAdminStyleSuggestionEndpoints();
        app.MapAdminSldStyleEndpoints();
        app.MapLicenseAdminEndpoints();
        app.MapLicenseEndpoints();
        app.MapAdminRasterLimitsEndpoints();
        app.MapCacheAdminEndpoints();
        app.MapGeocodingAdminEndpoints();
        app.MapGeocodingReferenceDataImportEndpoints();
        app.MapGeoprocessingUsageEndpoints();
        app.MapFeatureOverviewEndpoints();
        app.MapRateLimitEndpoints();
        app.MapAgentAuthorityEndpoints();
        app.MapTenantAdminEndpoints();
        app.MapComplianceAdminEndpoints();
        app.MapSecureConnectionEndpoints();
        app.MapObjectStorageConnectionEndpoints();
        if (app.Configuration.GetValue<bool>("Experimental:Features:FederatedQuery", false))
        {
            app.MapFederationEndpoints();
        }
        app.MapRuntimeCorsEndpoints();
        app.MapRuntimeServerSettingsEndpoints();
        app.MapBasemapTileProxyEndpoints();
    }

    private static void MapAdminConsoleAndWorkspaceEndpoints(WebApplication app)
    {
        app.MapConsoleJobEndpoints();
        app.MapShareAdminEndpoints();
        app.MapAdminLive();
        app.MapConsoleSessionEndpoints();
        app.MapConsoleAccessEndpoints();
        app.MapConsoleContentEndpoints();
        app.MapConsoleActionEndpoints();
        app.MapConsoleShareEndpoints();
        app.MapCatalogDiscoveryEndpoints();
        app.MapConsoleSharePublicEndpoints();
        app.MapConsoleOpenDataEndpoints();
        app.MapLocalProcessWorkspaces();
        app.MapWorkflowPackageEndpoints();
        app.MapOperationsEndpoints();
        ContentPublicationEndpoints.MapContentPublicationEndpoints(app);
        EmbedGovernanceEndpoints.MapEmbedGovernanceEndpoints(app);
        app.MapPackageReviewEndpoints();
        app.MapOperationsProgressEndpoints();
        app.MapFeatureChangeEventsEndpoints();
        app.MapExportAdminEndpoints();
    }

    private static void MapAdminObservabilityAndMonitoringEndpoints(
        WebApplication app,
        ServerSurfaceRouteOptions options)
    {
        app.MapAdminObservabilityEndpoints();
        app.MapOpsObservabilityEndpoints();
        app.MapOperateStatusEndpoints();

        var geofenceAlertsEnabled = Honua.Alerts.GeofenceAlertsCapability.IsEnabled(app.Configuration);
        if (geofenceAlertsEnabled)
        {
            app.MapAlertAdminEndpoints();
            app.MapAlertOpsAdminEndpoints();
            app.MapObservabilityAlertEndpoints();
        }

        app.MapObservabilityAuditEndpoints();
        Honua.Server.Features.Admin.LayerUsage.LayerUsageEndpoints.MapLayerUsageEndpoints(app);
        app.MapObservabilityEventEndpoints();
        app.MapInvestigationEndpoints();
        app.MapOperateObservabilityFixtureEndpoints();
        app.MapCacheOperationsEndpoints();
        app.MapStreamingOperationsEndpoints();
        app.MapGeocodingOperationsEndpoints();
        app.MapFeatureStreamConformanceEndpoints();
        app.MapMobileExceptionIngestionEndpoints();
        if (options.OfflineSyncEnabled)
        {
            app.MapFieldCollectionSyncEndpoints();
            app.MapScopedChangeFeedEndpoints();
        }
        app.MapMetricsEndpoints();
        app.MapDatabasePerformanceEndpoints();
        app.MapProductionMonitoringEndpoints();
        app.MapEnhancedPerformanceEndpoints();
    }

    private static void MapAdminImportAndTileEndpoints(WebApplication app)
    {
        app.MapImportEndpoints(AdminConnectImportOperationCatalog.Definitions);
        app.MapStagedUploadEndpoints();
        app.MapMigrationScannerEndpoints();
        app.MapGeoServicesMigrationEvidenceEndpoints();
        app.MapToolboxTranslationEndpoints();
        app.MapMigrationPerformanceEvidenceEndpoints();
        app.MapRasterImportEndpoints(AdminConnectImportOperationCatalog.Definitions);
        app.MapGeoservicesImportEndpoints();
        app.MapMigrationBatchEndpoints();
        app.MapGeoServerImportEndpoints();
        app.MapOgcApiFeaturesImportEndpoints();
        app.MapOgcWfsImportEndpoints();
        app.MapOgcCoverageImportEndpoints();
        app.MapOgcWcsImportEndpoints();
        app.MapMigrationRunAdminEndpoints();
        app.MapOgcTileCacheExportEndpoints();
        app.MapExportEndpoints();
        app.MapTileOperationsEndpoints();
    }

    private static void MapGrpcSurfaceEndpoints(
        WebApplication app,
        ServerSurfaceRouteOptions options)
    {
#if !HONUA_EXCLUDE_GRPC
        if (!options.GrpcSurfaceEnabled)
        {
            return;
        }

        if (options.SurfacePlane.IncludesPublic)
        {
            MapPublicGrpcServices(app, options.EnabledProtocols);
        }

        if (options.SurfacePlane.IncludesAdmin)
        {
            app.MapGrpcService<Honua.Server.Features.Spec.HonuaSpecService>()
                .WithBodyLimitRefusal()
                .RequireAdminAuthorization()
                .WithRouteAgentRule("/PlanSpec", "Changes nothing.");
        }

        app.MapGrpcHealthChecksService().WithMessageSizeLimit(HealthMessageBytes);

        if (app.Environment.IsDevelopment())
        {
            app.MapGrpcReflectionService();
        }
#else
        _ = app;
        _ = options;
#endif
    }

#if !HONUA_EXCLUDE_GRPC
    // A health request holds one service name.
    private const int HealthMessageBytes = 4096;

    private static readonly string[] _planRpcSuffixes =
        ["/ValidatePlan", "/DryRunPlan", "/ExecutePlan", "/ExecutePlanStream", "/SubmitJob"];

    // Every RPC that carries a plan accepts the same plan size.
    private static void DeclarePlanRequests(GrpcServiceEndpointConventionBuilder processService)
        => processService.Add(static endpoint =>
        {
            if (endpoint is RouteEndpointBuilder { RoutePattern.RawText: { } route }
                && _planRpcSuffixes.Any(suffix => route.EndsWith(suffix, StringComparison.Ordinal)))
            {
                endpoint.Metadata.Add(HandlerAuthorizedEndpointMetadata.Instance);
            }
        });

    private static void MapPublicGrpcServices(WebApplication app, IReadOnlySet<string> enabledProtocols)
    {
        Honua.Server.Features.Protocols.Grpc.HonuaFeatureService.DeclareRequestKinds(
            app.MapGrpcService<Honua.Server.Features.Protocols.Grpc.HonuaFeatureService>().WithBodyLimitRefusal());
        Honua.Server.Features.Protocols.Grpc.AttachmentDownloadEndpoints.MapAttachmentDownloadEndpoints(app);
        DeclarePlanRequests(app.MapGrpcService<Honua.Geoprocessing.HonuaProcessService>().WithBodyLimitRefusal());
        if (enabledProtocols.Contains("scene")
            && CapabilityFlagOptions.IsExperimentalEnabled(app.Configuration, "scene.catalog"))
        {
            app.MapGrpcService<Honua.Scene.Grpc.HonuaSceneGrpcService>().WithBodyLimitRefusal();
        }
        if (enabledProtocols.Contains("scene")
            && CapabilityFlagOptions.IsExperimentalEnabled(app.Configuration, "serve.3d-tiles-scene"))
        {
            app.MapGrpcService<Honua.Scene.Grpc.HonuaTileGrpcService>().WithBodyLimitRefusal();
        }
        app.MapGrpcService<Honua.Scene.Grpc.HonuaElevationGrpcService>().WithBodyLimitRefusal();
    }
#endif
}
