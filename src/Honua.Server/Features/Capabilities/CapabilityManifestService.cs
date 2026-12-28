// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using Honua.Core.Configuration;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Mobile.FieldCollection.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Server.Features.Capabilities.Models;
using Honua.Import;
using Honua.Migration;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.Licensing;
using Honua.ControlPlane;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Security;
#if !HONUA_EXCLUDE_GEOSERVICES
using Honua.Protocols.GeoServices;
#endif
using Honua.Protocols.Ogc.Common;
#if !HONUA_EXCLUDE_STAC
using Honua.Protocols.Stac.Models;
#endif
using Honua.Server.Features.Protocols.Grpc;
using Honua.Server.Features.Streaming;
using Honua.Server.Startup;
using Honua.ServiceDefaults;

namespace Honua.Server.Features.Capabilities;

internal interface ICapabilityManifestService
{
    Task<CapabilityManifestDocument> GetManifestAsync(
        CapabilityManifestRequest request,
        CancellationToken cancellationToken = default);
}

internal readonly record struct CapabilityManifestRequest(
    ClaimsPrincipal Principal,
    string? TenantId,
    TenantContextSource TenantSource,
    string? Environment,
    string? WorkspaceId,
    bool Authenticated);

internal sealed class CapabilityManifestService(
    CapabilityManifestOptionsSnapshot options,
    ILicenseEntitlementService entitlementService,
    IConsoleActionEvaluator consoleActionEvaluator,
    IMetadataV2EnvironmentSnapshotReader environmentSnapshotReader,
    CapabilityManifestRuntimeInventory runtimeInventory,
    WarehouseProviderDecisions warehouseProviders,
    ICapabilityRegistry capabilityRegistry,
    IEnumerable<IH3CapabilityChecker> h3CapabilityCheckers,
    ILogger<CapabilityManifestService> logger) : ICapabilityManifestService
{
    internal const string BackgroundImportCapabilityId = "import.background";

    internal const string ObjectStoreImportCapabilityId = "import.objectStore";

    internal const string AggregateCapabilityId = "query.aggregate";

    internal const string TravelTimeAreasCapabilityId = "routing.travel-time-areas";

    private const string AuthorizationNotice =
        "Manifest availability is informational only; operation endpoints remain the source of truth for authorization, tenant, environment, license, and resource checks.";

    private static readonly string[] SpatialAnalyticsEntitlementKeys =
    [
        "analytics.clustering",
        "analytics.spatial-join",
        "analytics.buffer-aggregate",
        "analytics.density"
    ];

    private static readonly CapabilityManifestPackages StaticPackages = BuildPackages();
    private static readonly CapabilityManifestLink[] StaticLinks = BuildLinks();

    public async Task<CapabilityManifestDocument> GetManifestAsync(
        CapabilityManifestRequest request,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "honua.capabilities.manifest",
            ActivityKind.Server);
        activity?.SetTag("honua.tenant.source", request.TenantSource.ToString());
        activity?.SetTag("honua.capabilities.environment_requested", !string.IsNullOrWhiteSpace(request.Environment));
        activity?.SetTag("honua.capabilities.workspace_requested", !string.IsNullOrWhiteSpace(request.WorkspaceId));
        activity?.SetTag("honua.capabilities.authenticated", request.Authenticated);

        var snapshot = entitlementService.GetSnapshot();
        var callerCapabilities = await consoleActionEvaluator
            .ResolveCapabilitiesAsync(request.Principal, cancellationToken)
            .ConfigureAwait(false);
        var callerCapabilitySet = new HashSet<string>(callerCapabilities, StringComparer.Ordinal);
        var environment = await ResolveEnvironmentAsync(request.Environment, cancellationToken).ConfigureAwait(false);
        var workspaceAvailable = ResolveWorkspaceAvailability(request.Principal, request.WorkspaceId, request.Authenticated);
        var policyContext = new CapabilityPolicyContext(
            snapshot,
            callerCapabilitySet,
            request.Authenticated,
            environment.Available,
            workspaceAvailable,
            request.WorkspaceId);
        var batchCapabilities = await ResolveBatchCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        var h3Available = await ResolveH3AvailabilityAsync(cancellationToken).ConfigureAwait(false);
        var limits = BuildLimits(batchCapabilities);
        limits = limits with { Analysis = limits.Analysis with { H3Available = h3Available } };
        var operationCapabilities = await ResolveOperationCapabilitiesAsync(request.Environment, cancellationToken)
            .ConfigureAwait(false);

        // The registry-derived composition resolves protocol capabilities through
        // the shared edition/experimental gate. File import/export availability is
        // appended from the same direction descriptors in both composition modes.
        var gateContext = BuildGateContext(snapshot.Edition, request.Environment);

        var baseCapabilities = options.ManifestFromRegistry
            ? BuildCapabilitiesFromRegistry(policyContext, gateContext, operationCapabilities)
            : BuildCapabilities(policyContext, operationCapabilities);
        baseCapabilities = StampRollbackTargets(baseCapabilities, operationCapabilities, policyContext);
        var objectStoreCapability = await BuildObjectStoreImportCapabilityAsync(policyContext, cancellationToken).ConfigureAwait(false);
        var capabilitiesList = new List<CapabilityManifestCapability>(baseCapabilities.Length + 16);
        capabilitiesList.AddRange(baseCapabilities);
        capabilitiesList.Add(BuildBackgroundImportCapability(policyContext));
        capabilitiesList.Add(objectStoreCapability);
        capabilitiesList.Add(BuildAggregateCapability(policyContext));
        capabilitiesList.Add(await BuildTravelTimeAreasCapabilityAsync(policyContext, cancellationToken).ConfigureAwait(false));
        capabilitiesList.AddRange(BuildFileFormatCapabilities(policyContext, request.Principal));
        var projection = runtimeInventory.RoutedCapabilities.Projection;
        var capabilities = projection.ApplyAll(ApplyCompiledProtocolProfile(capabilitiesList.ToArray()));
        var packages = options.ManifestFromRegistry
            ? BuildPackagesFromRegistry(gateContext)
            : StaticPackages;
        var unavailableCount = capabilities.Count(static c => !c.Available);
        var manifest = new CapabilityManifestDocument
        {
            IssuedAt = DateTimeOffset.UtcNow,
            Scope = new CapabilityManifestScope
            {
                TenantId = options.TenantContextEnabled ? request.TenantId : null,
                TenantSource = options.TenantContextEnabled ? request.TenantSource.ToString() : null,
                Environment = request.Environment,
                WorkspaceId = request.WorkspaceId,
                WorkspaceAvailable = workspaceAvailable,
                WorkspaceReasonCode = request.WorkspaceId is null || workspaceAvailable
                    ? null
                    : CapabilityReasonCodes.InsufficientPolicy,
                Authenticated = request.Authenticated
            },
            Server = options.GetOrCreateServerInfo(runtimeInventory.EnvironmentName, BuildServerInfo),
            Environment = environment,
            Packages = packages,
            Capabilities = capabilities,
            Transports = options.GetOrCreateTransports(BuildTransports),
            Limits = limits,
            Policies = BuildPolicies(snapshot, callerCapabilities),
            DeploymentProfile = options.DeploymentProfile,
            DataStores = request.Authenticated ? new CapabilityManifestDataStores
            {
                InstalledProviders = options.GetOrCreateInstalledProviders(
                    () => runtimeInventory.FeatureDataProviders.Order(StringComparer.Ordinal).ToArray())
            } : null,
            Projection = projection.ToDocumentInfo(),
            Links = StaticLinks
        };

        activity?.SetTag("honua.license.edition", snapshot.Edition.ToString());
        activity?.SetTag("honua.capabilities.count", capabilities.Length);
        activity?.SetTag("honua.capabilities.unavailable_count", unavailableCount);
        if (logger.IsEnabled(LogLevel.Information))
        {
            var tenantSource = request.TenantSource.ToString();
            var environmentRequested = !string.IsNullOrWhiteSpace(request.Environment);
            var workspaceRequested = !string.IsNullOrWhiteSpace(request.WorkspaceId);
            CapabilityManifestLog.ManifestGenerated(
                logger,
                tenantSource,
                environmentRequested,
                workspaceRequested,
                request.Authenticated,
                capabilities.Length,
                unavailableCount);
        }

        return manifest;
    }

    private IEnumerable<CapabilityManifestCapability> BuildFileFormatCapabilities(
        CapabilityPolicyContext context, ClaimsPrincipal principal)
    {
        var plugins = runtimeInventory.ActiveOutputFormats
            .ToDictionary(format => "format.write." + format.FormatId.ToLowerInvariant(), StringComparer.Ordinal);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var descriptor in capabilityRegistry.All.Where(d => d.Category is "format-read" or "format-write"))
        {
            var read = descriptor.Category == "format-read";
            var supported = descriptor.ImplementationStatus == CapabilityImplementationStatus.Served
                || (!read && plugins.ContainsKey(descriptor.Id));
            emitted.Add(descriptor.Id);
            yield return Capability(descriptor.Id, descriptor.Category, context,
                maturity: supported ? CapabilityMaturity.Implemented : descriptor.Maturity,
                supported: supported,
                configured: !read || runtimeInventory.HasFileImportService,
                entitlementKey: read ? "import.file" : null,
                requiresAuthentication: true,
                callerAuthorized: CanUseFileFormats(principal, read),
                unavailableReasonOverride: CapabilityReasonCodes.DependencyUnavailable);
        }

        foreach (var id in plugins.Keys.Order(StringComparer.Ordinal).Where(id => !emitted.Contains(id)))
        {
            yield return Capability(id, "format-write", context, requiresAuthentication: true,
                callerAuthorized: CanUseFileFormats(principal, read: false));
        }
    }

    private static bool CanUseFileFormats(ClaimsPrincipal principal, bool read) =>
        (principal.IsInRole("admin") || principal.IsInRole(AdminApiKeyPermission.ScopedAdminRole))
        && AdminApiKeyPermission.IsAuthorized(principal, read ? HttpMethods.Post : HttpMethods.Get);

    private async ValueTask<CapabilityManifestEnvironment> ResolveEnvironmentAsync(
        string? environment,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(environment))
        {
            return new CapabilityManifestEnvironment
            {
                Requested = false,
                Available = true
            };
        }

        try
        {
            var snapshot = await environmentSnapshotReader
                .GetCurrentAsync(environment, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is null)
            {
                return new CapabilityManifestEnvironment
                {
                    EnvironmentId = environment,
                    Requested = true,
                    Available = false,
                    ReasonCode = CapabilityReasonCodes.EnvironmentUnavailable
                };
            }

            return new CapabilityManifestEnvironment
            {
                EnvironmentId = snapshot.Graph.Environment,
                Requested = true,
                Available = true,
                Revision = snapshot.Revision,
                LoadedAt = snapshot.LoadedAt
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: best-effort environment snapshot lookup for the
            // capability manifest; any failure is reported as an unavailable environment
            // entry below rather than failing the whole manifest response.
            CapabilityManifestLog.EnvironmentSnapshotFailed(logger, environment, ex);
            return new CapabilityManifestEnvironment
            {
                EnvironmentId = environment,
                Requested = true,
                Available = false,
                ReasonCode = CapabilityReasonCodes.EnvironmentUnavailable
            };
        }
    }

    private CapabilityManifestServerInfo BuildServerInfo()
    {
        var identity = options.DeploymentIdentity;
        return new CapabilityManifestServerInfo
        {
            // serverVersion stays the mutable release version. The immutable deployment
            // identity is a separate field so evidence consumers can bind a retained
            // artifact to exact code/image content (REQ-004).
            //
            // Read through the SAME normalizer the streaming capability surface uses, rather
            // than the raw InformationalVersion: with SourceLink or SemVer build metadata
            // (`1.0.0+<sha>`) the raw value would differ between the two documents for one
            // running server and mix immutable build identity back into a field documented as
            // mutable.
            ServerVersion = identity.ReleaseVersion,
            ApiVersion = "v1",
            MetadataApiVersion = MetadataV2Constants.ApiVersion,
            MetadataSchemaVersion = MetadataV2Constants.SchemaVersion,
            DeploymentEnvironment = runtimeInventory.EnvironmentName,
            DeploymentRevision = identity.Revision,
            DeploymentRevisionSource = identity.RevisionSource,
            ServerRevision = identity.Revision
        };
    }

    private static CapabilityManifestPackages BuildPackages()
    {
        return new CapabilityManifestPackages
        {
            SchemaVersions = BuildPackageSchemaVersions(),
            Families =
            [
                new CapabilityManifestPackageFamily
                {
                    Id = "metadata-v2-graph",
                    Kind = "metadata",
                    SchemaVersion = MetadataV2Constants.SchemaVersion,
                    Supported = true
                },
                new CapabilityManifestPackageFamily
                {
                    Id = "metadata-release-package",
                    Kind = "publication",
                    SchemaVersion = MetadataV2Constants.ApiVersion,
                    Supported = true
                },
                new CapabilityManifestPackageFamily
                {
                    Id = "gitops-metadata-release-manifest",
                    Kind = "gitops",
                    SchemaVersion = MetadataV2Constants.ApiVersion,
                    Supported = true
                },
                new CapabilityManifestPackageFamily
                {
                    Id = "map",
                    Kind = "map",
                    SchemaVersion = "honua_map.v1",
                    Supported = true
                },
                new CapabilityManifestPackageFamily
                {
                    Id = "app",
                    Kind = "app",
                    SchemaVersion = "honua_app.v1",
                    Supported = true
                }
            ],
            StorageFamilies = BuildStorageFamilies(),
            PublicationFamilies = BuildPublicationFamilies()
        };
    }

    private CapabilityManifestPackages BuildPackagesFromRegistry(CapabilityGateContext gateContext)
    {
        var families = new List<CapabilityManifestPackageFamily>();
        foreach (var descriptor in capabilityRegistry.All)
        {
            if (!PackageWireById.TryGetValue(descriptor.Id, out var wire))
            {
                continue;
            }

            var resolution = CapabilityGateResolver.Resolve(descriptor, gateContext);
            if (IsExperimentalDisabled(resolution))
            {
                // Experimental-and-flag-off package family: omit it (wire-compatible).
                continue;
            }

            families.Add(new CapabilityManifestPackageFamily
            {
                Id = wire.Id,
                Kind = wire.Kind,
                SchemaVersion = descriptor.PackageSchemaVersion
                    ?? throw new InvalidOperationException(
                        $"Package capability '{descriptor.Id}' is missing a PackageSchemaVersion."),
                Supported = resolution.Enabled
            });
        }

        return new CapabilityManifestPackages
        {
            SchemaVersions = BuildPackageSchemaVersions(),
            Families = families.ToArray(),
            StorageFamilies = BuildStorageFamilies(),
            PublicationFamilies = BuildPublicationFamilies()
        };
    }

    private static string[] BuildPackageSchemaVersions()
        =>
        [
            CapabilityManifestConstants.SchemaVersion,
            MetadataV2Constants.ApiVersion,
            MetadataV2Constants.SchemaVersion,
            "honua_map.v1",
            "honua_app.v1"
        ];

    private static string[] BuildStorageFamilies()
        => Enum.GetValues<MetadataV2StorageType>()
            .Where(value => value != MetadataV2StorageType.Unknown)
            .Select(ToWireValue)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string[] BuildPublicationFamilies()
        => Enum.GetValues<MetadataV2LayerType>()
            .Where(value => value != MetadataV2LayerType.Unknown)
            .Select(ToWireValue)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static readonly Dictionary<string, (string Id, string Kind)> PackageWireById =
        new Dictionary<string, (string Id, string Kind)>(StringComparer.Ordinal)
        {
            ["package.metadata-v2"] = ("metadata-v2-graph", "metadata"),
            ["package.release-package"] = ("metadata-release-package", "publication"),
            ["package.gitops-manifest"] = ("gitops-metadata-release-manifest", "gitops"),
            ["package.map"] = ("map", "map"),
            ["package.app"] = ("app", "app"),
        };

    private CapabilityManifestCapability[] BuildCapabilities(
        CapabilityPolicyContext context,
        OperationCapabilitySummary operationCapabilities)
    {
        var alertOptionsValue = options.Alerts;
        var mtlsOptions = options.ClientCertificate;
        var syncSupported = IsFieldCollectionSyncSupported();
        var deployTargetCount = options.ControlPlane.DeployTargets.Count;
        var workloadCount = options.ControlPlane.ExecutionWorkloads.Count;

        return
        [
            Capability("package.metadata-v2", "packages", context),
            Capability("package.release-package", "packages", context, policyCapability: "catalog.publish", requiresEnvironment: true),
            Capability("package.gitops-manifest", "packages", context, policyCapability: "catalog.publish", requiresEnvironment: true),
            Capability("package.map", "packages", context, policyCapability: "studio.edit"),
            Capability("package.app", "packages", context, policyCapability: "studio.edit"),

            .. BuildWarehouseCapabilities(context),

            Capability("temporal.filtering", "temporal", context, entitlementKey: "temporal.filtering"),
            Capability("temporal.extent-discovery", "temporal", context, entitlementKey: "temporal.extent-discovery"),
            Capability("temporal.histogram", "temporal", context, entitlementKey: "temporal.histogram"),
            Capability("temporal.time-series-tiles", "temporal", context, entitlementKey: "temporal.time-series-tiles"),
            Capability("temporal.animation-api", "temporal", context, entitlementKey: "temporal.animation-api"),

            Capability("serve.3d-tiles-scene", "scene", context,
                maturity: CapabilityMaturity.Experimental,
                configured: IsExperimentalEnabled("serve.3d-tiles-scene")),
            Capability("serve.i3s-scene", "scene", context,
                maturity: CapabilityMaturity.Experimental,
                configured: IsExperimentalEnabled("serve.i3s-scene"),
                entitlementKey: "serve.i3s-scene"),
            Capability("serve.3d-geovolumes", "scene", context,
                maturity: CapabilityMaturity.Experimental,
                configured: IsExperimentalEnabled("serve.3d-geovolumes")),
            Capability("serve.ogc-api-edr", "serve", context,
                maturity: CapabilityMaturity.Preview,
                configured: options.ExperimentalCapabilityFlags.IsExperimentalEnabled("serve.ogc-api-edr")),
            Capability("scene.catalog", "scene", context,
                maturity: CapabilityMaturity.Experimental,
                configured: IsExperimentalEnabled("scene.catalog")),
            Capability("scene.bim-ingest", "scene", context,
                maturity: CapabilityMaturity.Experimental,
                configured: IsExperimentalEnabled("scene.bim-ingest"),
                entitlementKey: FeatureCatalog.SceneBimIngestKey),
            Capability("scene.pointcloud-ingest", "scene", context,
                maturity: CapabilityMaturity.Experimental,
                configured: IsExperimentalEnabled("scene.pointcloud-ingest"),
                entitlementKey: FeatureCatalog.ScenePointCloudIngestKey),
            Capability("sync.offline", "sync", context,
                maturity: CapabilityMaturity.Preview,
                supported: syncSupported,
                configured: IsExperimentalEnabled("sync.offline"),
                entitlementKey: FeatureCatalog.FieldOpsOfflineSyncKey,
                policyCapability: "features.edit",
                requiresWorkspace: true),
            Capability("admin.multi-tenancy", "control-plane", context,
                maturity: CapabilityMaturity.Internal,
                configured: options.ExperimentalCapabilityFlags.IsExperimentalEnabled("admin.multi-tenancy")
                    && options.TenantSchemaRoutingEnabled,
                entitlementKey: FeatureCatalog.MultiTenancyKey,
                requiresAuthentication: true),
            Capability("realtime.feature-streams", "realtime", context,
                maturity: CapabilityMaturity.Experimental,
                configured: options.ExperimentalCapabilityFlags.IsExperimentalEnabled("realtime.feature-streams"),
                entitlementKey: "streaming.feature-subscriptions"),
            Capability("serve.sensorthings", "realtime", context,
                maturity: CapabilityMaturity.Implemented),
            Capability("serve.geoservices-imageserver", "raster", context,
                maturity: CapabilityMaturity.Implemented),
            Capability("serve.wmts", "raster", context,
                maturity: CapabilityMaturity.Preview),
            Capability("serve.ogc-api-coverages", "raster", context,
                maturity: CapabilityMaturity.Preview),
            Capability("alerts.geofence", "alerts", context,
                maturity: CapabilityMaturity.Preview,
                entitlementKey: "alerts.enter-exit",
                configured: alertOptionsValue.Enabled
                    && options.ExperimentalCapabilityFlags.IsExperimentalEnabled("alerts.geofence")),
            // A compute backend is always registered, so `supported` alone over-claims: without
            // the durable job store in the system database nothing can be submitted.
            Capability("jobs.runner", "jobs", context, supported: workloadCount > 0 || runtimeInventory.BatchBackends.Count > 0, requiresAuthentication: true, requiresDurableJobStore: true),
            Capability("ai.spec-apply", "ai", context, entitlementKey: FeatureCatalog.AiSpecApplyKey),
            Capability("gitops.release-manifest", "gitops", context, configured: deployTargetCount > 0, policyCapability: "catalog.publish", requiresEnvironment: true),

            Capability("transport.grpc", "transports", context),
            Capability("transport.grpc-web", "transports", context),
            Capability("transport.native-grpc", "transports", context),
            Capability("transport.mcp", "transports", context),
            Capability("transport.qgis", "transports", context),
            Capability("security.mtls", "security", context,
                maturity: CapabilityMaturity.Experimental,
                entitlementKey: FeatureCatalog.MtlsClientCertificateKey,
                configured: mtlsOptions.Mode != ClientCertificateAuthenticationMode.Disabled
                    && IsExperimentalEnabled("security.mtls")),

            Capability("preview.file-import", "preview", context, entitlementKey: "import.file", policyCapability: "metadata.write"),
            Capability("query.features", "query", context),
            Capability(
                "analysis.spatial",
                "analysis",
                context,
                entitlementKeys: SpatialAnalyticsEntitlementKeys,
                policyCapability: "features.query"),
            Capability("publication.metadata-release", "publication", context, policyCapability: "catalog.publish", requiresEnvironment: true),
            Capability("upload.file", "upload", context, entitlementKey: "import.file", policyCapability: "metadata.write"),
            Capability("edit.features", "edit", context, entitlementKey: FeatureCatalog.FeatureServerEditsKey, policyCapability: "features.edit"),

            // Collaborative-editing leases. Enforcement ships on every feature-write
            // path, so `supported` is true unconditionally; `available` follows whether the
            // deployment supplied an IFeatureLockAuthorizer, because the shipped one denies
            // every claim and an "available" lease nobody can take is the exact over-claim
            // this manifest exists to prevent.
            Capability("collaboration.feature-locks", "collaboration", context,
                configured: runtimeInventory.FeatureLockAuthorizerConfigured,
                requiresAuthentication: true),
            // Cross-node leases need the PostgreSQL store, and like every lease they need an authorizer that
            // can grant one. Without the store the in-process fallback is a missing dependency, not a gap.
            Capability("collaboration.feature-locks.cross-node", "collaboration", context,
                configured: runtimeInventory.HasSharedFeatureLockStore && runtimeInventory.FeatureLockAuthorizerConfigured,
                unavailableReasonOverride: runtimeInventory.HasSharedFeatureLockStore
                    ? null
                    : CapabilityReasonCodes.DependencyUnavailable,
                requiresAuthentication: true),
            // Console catalog, share and open-data state survives a restart only in the system database.
            // Anonymous: public share pages read it before anyone signs in.
            Capability("console.content.persistent", "console", context,
                configured: runtimeInventory.HasDurableConsoleContent,
                unavailableReasonOverride: runtimeInventory.HasDurableConsoleContent
                    ? null
                    : CapabilityReasonCodes.DependencyUnavailable),
            Capability("edit.geoservices-version-tokens", "edit", context,
                maturity: CapabilityMaturity.Planned,
                supported: false),
            // Branch versioning (VMS) — built-experimental, gated OFF the GA surface by
            // default (ADR-0058). Mirrors the registry descriptor order
            // (CapabilityRegistry.BuildManifestCapabilityDescriptors) so the hand-curated and
            // registry-derived Capabilities[] stay byte-identical.
            Capability("versioning.branch", "versioning", context,
                maturity: CapabilityMaturity.Experimental,
                entitlementKey: FeatureCatalog.BranchVersioningKey,
                configured: IsExperimentalEnabled("versioning.branch")),
            // Aggregated operate status (A12) — the server-authoritative operate/status surface. Ungated
            // GA; read-authorized (ops:read) at the HTTP layer. Kept last to mirror the registry order.
            Capability("operate.status", "operate", context, requiresAuthentication: true),
            Capability("identity.portal-sharing", "identity", context,
                maturity: CapabilityMaturity.Implemented,
                configured: options.PortalSharingReadSurfaceEnabled,
                entitlementKey: "identity.portal-sharing"),
            Capability("process.ogc-api-processes", "process", context,
                maturity: CapabilityMaturity.Preview),
            .. BuildOperationCapabilities(context, operationCapabilities)
        ];
    }

    private CapabilityManifestCapability[] BuildCapabilitiesFromRegistry(
        CapabilityPolicyContext context,
        CapabilityGateContext gateContext,
        OperationCapabilitySummary operationCapabilities)
    {
        var specs = BuildManifestCapabilitySpecs(operationCapabilities);
        var capabilities = new List<CapabilityManifestCapability>(specs.Count);
        foreach (var descriptor in capabilityRegistry.All)
        {
            if (!IsManifestCapability(descriptor))
            {
                continue;
            }

            var spec = specs.GetValueOrDefault(descriptor.Id, ManifestCapabilitySpec.Default);
            var resolution = CapabilityGateResolver.Resolve(descriptor, gateContext);
            // A declared implementation gap is not supported, whatever its spec says. Derived
            // from the descriptor rather than restated in the spec map so this path and the
            // hand-curated roster cannot disagree about which capabilities are gaps.
            var served = descriptor.ImplementationStatus == CapabilityImplementationStatus.Served;
            var lifecycleEnabled = descriptor.Maturity is not (CapabilityMaturity.Internal or CapabilityMaturity.Preview or CapabilityMaturity.Experimental)
                || !IsExperimentalDisabled(resolution);
            var configured = spec.Configured && lifecycleEnabled;
            capabilities.Add(Capability(
                descriptor.Id,
                descriptor.Category,
                context,
                maturity: descriptor.Maturity,
                supported: spec.Supported && served,
                configured: configured,
                unavailableReasonOverride: lifecycleEnabled
                    ? spec.UnavailableReason
                    : Core.Features.Capabilities.CapabilityReasonCodes.ExperimentalDisabled,
                entitlementKey: spec.EntitlementKey,
                entitlementKeys: spec.EntitlementKeys,
                policyCapability: spec.PolicyCapability,
                requiresAuthentication: spec.RequiresAuthentication,
                requiresEnvironment: spec.RequiresEnvironment,
                requiresWorkspace: spec.RequiresWorkspace,
                requiresDurableJobStore: spec.RequiresDurableJobStore));
        }

        // codeql[cs/linq/missed-where]: adds a capability only when that id is not already present
        foreach (var capability in BuildOperationCapabilities(context, operationCapabilities))
        {
            if (capabilities.All(existing => !string.Equals(existing.Id, capability.Id, StringComparison.Ordinal)))
            {
                capabilities.Add(capability);
            }
        }

        return capabilities.ToArray();
    }

    private CapabilityManifestCapability[] BuildOperationCapabilities(
        CapabilityPolicyContext context,
        OperationCapabilitySummary operationCapabilities)
        =>
        [
            Capability("ops.findings", "operate", context, requiresAuthentication: true),
            // The governed proposal/approval control plane (honua_admin_* approval-gated tools,
            // /api/v1/admin/proposals) persists in the system database. The tools
            // advertise on every topology; this entry is what tells an agent, before it calls one,
            // that a host without the proposal store refuses with a dependency-unavailable receipt.
            Capability(OperationsProposalsCapabilityId, "operate", context,
                configured: options.ProposalStoreAvailable,
                unavailableReasonOverride: CapabilityReasonCodes.DependencyUnavailable,
                requiresAuthentication: true),
            Capability("ops.autonomy", "operate", context,
                configured: operationCapabilities.HasAutonomyPolicyStore,
                requiresAuthentication: true),
            Capability("deploy.rollback", "deploy", context,
                configured: operationCapabilities.HasDurableOperationStore
                    && operationCapabilities.AnyExecutableRollbackTarget,
                unavailableReasonOverride: operationCapabilities.HasDurableOperationStore
                    && !operationCapabilities.AnyExecutableRollbackTarget
                    ? RollbackNoExecutableTarget
                    : null,
                requiresAuthentication: true),
        ];

    private CapabilityManifestCapability[] BuildWarehouseCapabilities(CapabilityPolicyContext context)
        => warehouseProviders.All
            .Select(decision => Capability(
                decision.CapabilityId,
                "provider",
                context,
                maturity: CapabilityMaturity.Experimental,
                supported: decision.Supported,
                configured: IsWarehouseProviderRegistered(decision)))
            .ToArray();

    private Dictionary<string, ManifestCapabilitySpec> BuildManifestCapabilitySpecs(
        OperationCapabilitySummary operationCapabilities)
    {
        var syncSupported = IsFieldCollectionSyncSupported();
        var jobsSupported = options.ControlPlane.ExecutionWorkloads.Count > 0 || runtimeInventory.BatchBackends.Count > 0;
        var alertsConfigured = options.Alerts.Enabled;
        var gitopsConfigured = options.ControlPlane.DeployTargets.Count > 0;
        var mtlsConfigured = options.ClientCertificate.Mode != ClientCertificateAuthenticationMode.Disabled;

        return new Dictionary<string, ManifestCapabilitySpec>(64, StringComparer.Ordinal)
        {
            ["package.release-package"] = new() { PolicyCapability = "catalog.publish", RequiresEnvironment = true },
            ["package.gitops-manifest"] = new() { PolicyCapability = "catalog.publish", RequiresEnvironment = true },
            ["package.map"] = new() { PolicyCapability = "studio.edit" },
            ["package.app"] = new() { PolicyCapability = "studio.edit" },

            ["provider.redshift"] = WarehouseSpec(warehouseProviders.Redshift),
            ["provider.snowflake"] = WarehouseSpec(warehouseProviders.Snowflake),
            ["provider.databricks"] = WarehouseSpec(warehouseProviders.Databricks),

            ["temporal.filtering"] = new() { EntitlementKey = "temporal.filtering" },
            ["temporal.extent-discovery"] = new() { EntitlementKey = "temporal.extent-discovery" },
            ["temporal.histogram"] = new() { EntitlementKey = "temporal.histogram" },
            ["temporal.time-series-tiles"] = new() { EntitlementKey = "temporal.time-series-tiles" },
            ["temporal.animation-api"] = new() { EntitlementKey = "temporal.animation-api" },

            ["sync.offline"] = new()
            {
                Supported = syncSupported,
                EntitlementKey = FeatureCatalog.FieldOpsOfflineSyncKey,
                PolicyCapability = "features.edit",
                RequiresWorkspace = true,
            },
            ["serve.3d-tiles-scene"] = new(),
            ["serve.i3s-scene"] = new() { EntitlementKey = "serve.i3s-scene" },
            ["serve.3d-geovolumes"] = new(),
            ["scene.catalog"] = new(),
            ["scene.bim-ingest"] = new() { EntitlementKey = FeatureCatalog.SceneBimIngestKey },
            ["scene.pointcloud-ingest"] = new() { EntitlementKey = FeatureCatalog.ScenePointCloudIngestKey },
            ["admin.multi-tenancy"] = new()
            {
                Configured = options.TenantSchemaRoutingEnabled,
                EntitlementKey = FeatureCatalog.MultiTenancyKey,
                RequiresAuthentication = true,
            },
            ["realtime.feature-streams"] = new() { EntitlementKey = "streaming.feature-subscriptions" },
            ["alerts.geofence"] = new() { EntitlementKey = "alerts.enter-exit", Configured = alertsConfigured },
            ["jobs.runner"] = new() { Supported = jobsSupported, RequiresAuthentication = true, RequiresDurableJobStore = true },
            ["ai.spec-apply"] = new() { EntitlementKey = FeatureCatalog.AiSpecApplyKey },
            ["gitops.release-manifest"] = new()
            {
                Configured = gitopsConfigured,
                PolicyCapability = "catalog.publish",
                RequiresEnvironment = true,
            },

            ["security.mtls"] = new() { Configured = mtlsConfigured, EntitlementKey = FeatureCatalog.MtlsClientCertificateKey },
            ["preview.file-import"] = new() { EntitlementKey = "import.file", PolicyCapability = "metadata.write" },
            ["analysis.spatial"] = new()
            {
                EntitlementKeys = SpatialAnalyticsEntitlementKeys,
                PolicyCapability = "features.query",
            },
            ["publication.metadata-release"] = new() { PolicyCapability = "catalog.publish", RequiresEnvironment = true },
            ["upload.file"] = new() { EntitlementKey = "import.file", PolicyCapability = "metadata.write" },
            ["edit.features"] = new() { EntitlementKey = FeatureCatalog.FeatureServerEditsKey, PolicyCapability = "features.edit" },
            ["collaboration.feature-locks"] = new()
            {
                Configured = runtimeInventory.FeatureLockAuthorizerConfigured,
                RequiresAuthentication = true,
            },
            ["collaboration.feature-locks.cross-node"] = new()
            {
                Configured = runtimeInventory.HasSharedFeatureLockStore && runtimeInventory.FeatureLockAuthorizerConfigured,
                UnavailableReason = runtimeInventory.HasSharedFeatureLockStore ? null : CapabilityReasonCodes.DependencyUnavailable,
                RequiresAuthentication = true,
            },
            ["console.content.persistent"] = new()
            {
                Configured = runtimeInventory.HasDurableConsoleContent,
                UnavailableReason = runtimeInventory.HasDurableConsoleContent ? null : CapabilityReasonCodes.DependencyUnavailable,
            },
            ["versioning.branch"] = new() { EntitlementKey = FeatureCatalog.BranchVersioningKey },
            ["operate.status"] = new() { RequiresAuthentication = true },
            ["identity.portal-sharing"] = new()
            {
                Configured = options.PortalSharingReadSurfaceEnabled,
                EntitlementKey = "identity.portal-sharing",
            },
            ["process.ogc-api-processes"] = new(),
            ["ops.findings"] = new() { RequiresAuthentication = true },
            [OperationsProposalsCapabilityId] = ProposalStoreSpec(),
            ["ops.autonomy"] = new()
            {
                Configured = operationCapabilities.HasAutonomyPolicyStore,
                RequiresAuthentication = true,
            },
            ["deploy.rollback"] = new()
            {
                Configured = operationCapabilities.HasDurableOperationStore
                    && operationCapabilities.AnyExecutableRollbackTarget,
                RequiresAuthentication = true,
            },
        };
    }

    private ManifestCapabilitySpec ProposalStoreSpec()
        => new()
        {
            Configured = options.ProposalStoreAvailable,
            UnavailableReason = CapabilityReasonCodes.DependencyUnavailable,
            RequiresAuthentication = true,
        };

    private ManifestCapabilitySpec WarehouseSpec(WarehouseProviderDecision decision)
        => new()
        {
            Supported = decision.Supported,
            Configured = IsWarehouseProviderRegistered(decision),
        };

    private bool IsWarehouseProviderRegistered(WarehouseProviderDecision decision)
    {
        var registered = runtimeInventory.FeatureDataProviders.Contains(decision.ProviderName);
        if (warehouseProviders.InfrastructureCompositionApplied && registered != decision.Enabled)
        {
            throw new InvalidOperationException(
                $"Warehouse provider inventory drift: {decision.ProviderName} decision enabled={decision.Enabled} " +
                $"but runtime registration present={registered}.");
        }

        return registered;
    }

    private CapabilityGateContext BuildGateContext(HonuaEdition edition, string? environment)
        => new()
        {
            Edition = edition,
            DeploymentEnvironment = string.IsNullOrWhiteSpace(environment) ? null : environment,
            ExperimentalFlags = options.ExperimentalCapabilityFlags,
        };

    private static bool IsManifestCapability(CapabilityDescriptor descriptor)
        => !descriptor.Id.StartsWith(CapabilityRegistry.McpToolIdPrefix, StringComparison.Ordinal)
            && !descriptor.Id.StartsWith(CapabilityRegistry.McpResourceIdPrefix, StringComparison.Ordinal)
            && !descriptor.Id.StartsWith(CapabilityRegistry.DataFormatIdPrefix, StringComparison.Ordinal);

    private static bool IsExperimentalDisabled(CapabilityResolution resolution)
        => !resolution.Enabled
            && string.Equals(
                resolution.ReasonCode,
                Core.Features.Capabilities.CapabilityReasonCodes.ExperimentalDisabled,
                StringComparison.Ordinal);

    private bool IsExperimentalEnabled(string capabilityId)
        => options.ExperimentalCapabilityFlags.IsExperimentalEnabled(capabilityId);

    private CapabilityManifestCapability Capability(
        string id,
        string category,
        CapabilityPolicyContext context,
        CapabilityMaturity maturity = CapabilityMaturity.Implemented,
        bool supported = true,
        bool configured = true,
        string? entitlementKey = null,
        string[]? entitlementKeys = null,
        string? policyCapability = null,
        bool requiresAuthentication = false,
        bool callerAuthorized = true,
        bool requiresEnvironment = false,
        bool requiresWorkspace = false,
        bool requiresDurableJobStore = false,
        string? unavailableReasonOverride = null)
    {
        var available = true;
        string? reasonCode = null;
        var requiredEntitlementKeys = ResolveRequiredEntitlementKeys(entitlementKey, entitlementKeys);
        var minimumEdition = ResolveMinimumEdition(requiredEntitlementKeys);

        if (!supported)
        {
            available = false;
            reasonCode = CapabilityReasonCodes.Unsupported;
        }
        // A configured profile 404s every route it does not enable. Fold that into availability
        // for every capability that maps to one of those routes. An enabled key stays on the
        // gates below, and a capability with no mapped route is left unchanged.
        else if (IsRemovedByDeploymentProfile(id))
        {
            available = false;
            reasonCode = CapabilityReasonCodes.DeploymentProfileExcluded;
        }
        else if (!configured)
        {
            available = false;
            reasonCode = unavailableReasonOverride ?? CapabilityReasonCodes.DisabledByConfiguration;
        }
        // Checked ahead of the caller-scoped gates on purpose: an uncomposed substrate is a
        // property of the deployment, not of who is asking, so an anonymous probe of an install
        // without the system database must read `dependency-unavailable` rather than
        // `insufficient-policy`.
        else if (requiresDurableJobStore && !options.DurableJobRuntimeAvailable)
        {
            available = false;
            reasonCode = CapabilityReasonCodes.DependencyUnavailable;
        }
        else if (requiresEnvironment && !context.EnvironmentAvailable)
        {
            available = false;
            reasonCode = CapabilityReasonCodes.EnvironmentUnavailable;
        }
        else if (requiresWorkspace && string.IsNullOrWhiteSpace(context.WorkspaceId))
        {
            available = false;
            reasonCode = CapabilityReasonCodes.WorkspaceScopeRequired;
        }
        else if (requiresWorkspace && !context.WorkspaceAvailable)
        {
            available = false;
            reasonCode = CapabilityReasonCodes.InsufficientPolicy;
        }
        else if ((requiresAuthentication && !context.Authenticated) || !callerAuthorized)
        {
            available = false;
            reasonCode = CapabilityReasonCodes.InsufficientPolicy;
        }

        if (available && requiredEntitlementKeys.Length > 0)
        {
            foreach (var requiredEntitlementKey in requiredEntitlementKeys)
            {
                var decision = LicenseGate.CheckEntitlement(entitlementService, requiredEntitlementKey);
                if (!decision.IsActive)
                {
                    available = false;
                    reasonCode = ResolveEntitlementReasonCode(context.LicenseSnapshot, decision);
                    break;
                }
            }
        }

        if (available && policyCapability is not null && !HasPolicyCapability(context, policyCapability))
        {
            available = false;
            reasonCode = CapabilityReasonCodes.InsufficientPolicy;
        }

        return new CapabilityManifestCapability
        {
            Id = id,
            Category = category,
            Lifecycle = maturity == CapabilityMaturity.Preview ? "preview" : maturity.ToString().ToLowerInvariant(),
            OptInRequired = (maturity is CapabilityMaturity.Internal or CapabilityMaturity.Preview or CapabilityMaturity.Experimental)
                && (capabilityRegistry.Find(id)?.RequiresOptIn ?? true),
            Supported = supported,
            Available = available,
            ReasonCode = available ? null : reasonCode,
            EntitlementKey = entitlementKey,
            EntitlementKeys = entitlementKeys is { Length: > 0 } ? entitlementKeys : null,
            MinimumEdition = minimumEdition,
            MessageKey = available
                ? $"capabilities.{id}.available"
                : $"capabilities.{id}.{reasonCode}"
        };
    }

    private bool IsRemovedByDeploymentProfile(string manifestId)
    {
        var profile = options.DeploymentProfile;
        if (!profile.Configured)
        {
            return false;
        }

        return runtimeInventory.RoutedCapabilities.TryGetRoutedCapability(manifestId, out var capability)
            && Array.IndexOf(profile.EnabledCapabilities, capability) < 0;
    }

    private CapabilityManifestCapability[] ApplyCompiledProtocolProfile(
        CapabilityManifestCapability[] capabilities)
    {
        for (var i = 0; i < capabilities.Length; i++)
        {
            var capability = capabilities[i];
            if (!Honua.Infrastructure.Hosting.ProtocolProfile.IsCapabilityCompiled(capability.Id))
            {
                var excludedReason = Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded;
                capabilities[i] = capability with
                {
                    Supported = false,
                    Available = false,
                    ReasonCode = excludedReason,
                    MessageKey = $"capabilities.{capability.Id}.{excludedReason}",
                };
                continue;
            }

            if (options.IsCapabilityEnabledByProtocols(capability.Id))
            {
                continue;
            }

            var disabledReason = CapabilityReasonCodes.DisabledByConfiguration;
            capabilities[i] = capability with
            {
                Available = false,
                ReasonCode = disabledReason,
                MessageKey = $"capabilities.{capability.Id}.{disabledReason}",
            };
        }

        return capabilities;
    }

    private CapabilityManifestTransportState PublicProtocolTransport(
        string id,
        string module,
        string? contractVersion = null)
    {
        var enabled = options.SurfacePlane.IncludesPublic && options.IsProtocolModuleEnabled(module);
        return Transport(
            id,
            supported: true,
            available: enabled,
            reasonCode: enabled ? null : CapabilityReasonCodes.DisabledByConfiguration,
            contractVersion: contractVersion);
    }

    private CapabilityManifestTransportState ProtocolTransport(
        string id,
        string module,
        string? contractVersion = null)
    {
        var enabled = options.IsProtocolModuleEnabled(module);
        return Transport(
            id,
            supported: true,
            available: enabled,
            reasonCode: enabled ? null : CapabilityReasonCodes.DisabledByConfiguration,
            contractVersion: contractVersion);
    }

    private CapabilityManifestTransports BuildTransports()
    {
        var clientCertificate = options.ClientCertificate;
        var mtlsAvailable = clientCertificate.Mode != ClientCertificateAuthenticationMode.Disabled &&
            options.ExperimentalCapabilityFlags.IsExperimentalEnabled("security.mtls");
        var ogcHttpEnabled = options.SurfacePlane.IncludesPublic
            && (options.IsProtocolModuleEnabled("ogc-api") || options.IsProtocolModuleEnabled("ogc-classic"));
        var mcpTransportEnabled = options.SurfacePlane.IncludesAdmin
            && options.IsProtocolModuleEnabled("mcp")
            && options.McpEnabled;
        return new CapabilityManifestTransports
        {
            MtlsMode = ToWireValue(clientCertificate.Mode),
            ForwardedClientCertificateEnabled = clientCertificate.ForwardedCertificate.Enabled,
            Items =
            [
                Transport("rest-http", supported: true, available: true),
                // The three protocol surfaces advertise their rolled-up wire-contract
                // version (ADR-0058). The version constant is owned by
                // the protocol assembly that owns the surface, so the manifest cannot drift
                // from the surface it describes.
#if HONUA_EXCLUDE_GEOSERVICES
                Transport("geoservices-rest", supported: false, available: false,
                    Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded),
#else
                PublicProtocolTransport("geoservices-rest", "geoservices", contractVersion: GeoServicesContract.Version),
#endif
#if HONUA_EXCLUDE_OGC_API && HONUA_EXCLUDE_OGC_CLASSIC
                Transport("ogc-http", supported: false, available: false,
                    Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded),
#else
                Transport("ogc-http", supported: true, available: ogcHttpEnabled,
                    reasonCode: ogcHttpEnabled ? null : CapabilityReasonCodes.DisabledByConfiguration,
                    contractVersion: OgcContract.Version),
#endif
#if HONUA_EXCLUDE_ODATA
                Transport("odata", supported: false, available: false,
                    Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded),
#else
                PublicProtocolTransport("odata", "odata"),
#endif
#if HONUA_EXCLUDE_STAC
                Transport("stac", supported: false, available: false,
                    Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded),
#else
                PublicProtocolTransport("stac", "stac", contractVersion: StacContract.Version),
#endif
                Transport("tiles", supported: true, available: options.SurfacePlane.IncludesPublic,
                    reasonCode: options.SurfacePlane.IncludesPublic ? null : CapabilityReasonCodes.DisabledByConfiguration),
#if HONUA_EXCLUDE_GRPC
                Transport("grpc", supported: false, available: false,
                    Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded),
                Transport("grpc-web", supported: false, available: false,
                    Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded),
                Transport("native-grpc", supported: false, available: false,
                    Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded),
#else
                ProtocolTransport("grpc", "grpc"),
                ProtocolTransport("grpc-web", "grpc"),
                ProtocolTransport("native-grpc", "grpc"),
#endif
#if HONUA_EXCLUDE_MCP
                Transport("mcp", supported: false, available: false,
                    Core.Features.Capabilities.CapabilityReasonCodes.ProtocolProfileExcluded),
#else
                Transport("mcp", supported: true, available: mcpTransportEnabled,
                    reasonCode: mcpTransportEnabled ? null : CapabilityReasonCodes.DisabledByConfiguration),
#endif
                Transport("qgis", supported: true, available: options.SurfacePlane.IncludesPublic,
                    reasonCode: options.SurfacePlane.IncludesPublic ? null : CapabilityReasonCodes.DisabledByConfiguration),
                Transport("mtls", supported: true, available: mtlsAvailable,
                    mtlsAvailable ? null : Core.Features.Capabilities.CapabilityReasonCodes.ExperimentalDisabled)
            ]
        };
    }

    private static CapabilityManifestTransportState Transport(
        string id,
        bool supported,
        bool available,
        string? reasonCode = null,
        string? contractVersion = null)
        => new()
        {
            Id = id,
            Supported = supported,
            Available = available,
            ReasonCode = available ? null : reasonCode,
            MessageKey = available
                ? $"transports.{id}.available"
                : $"transports.{id}.{reasonCode}",
            ContractVersion = contractVersion
        };

    private CapabilityManifestLimits BuildLimits(BatchCapabilitySummary batchCapabilities)
    {
        var limits = options.Limits;
        var importLimits = limits.Imports;
        var featureStreamOptions = options.Streaming;
        var uploads = options.FileUpload;
        var uploadSecurity = options.FileUploadSecurity;
        var grpc = options.Grpc;
        var analyticsLimits = limits.Analytics;

        return new CapabilityManifestLimits
        {
            Preview = new CapabilityManifestPreviewLimits
            {
                MaxPreviewSizeBytes = importLimits.MaxImportSize,
                MaxPreviewFeatures = options.ImportLimits.MaxPreviewFeatures,
                MaxPreviewCountScan = options.ImportLimits.MaxPreviewCountScan
            },
            Query = new CapabilityManifestQueryLimits
            {
                DefaultRecordCount = limits.Query.DefaultRecordCount,
                MaxRecordCount = limits.Query.MaxRecordCount,
                MaxFeatures = limits.MaxFeatures,
                MaxPageSize = limits.MaxPageSize,
                QueryTimeoutSeconds = (int)Math.Ceiling(limits.Query.QueryTimeout.TotalSeconds),
                MaxBboxAreaSqKm = limits.Query.MaxBboxAreaSqKm,
                MaxFilterDepth = limits.Query.MaxFilterDepth,
                MaxSpatialOperations = limits.Query.MaxSpatialOperations
            },
            Analysis = new CapabilityManifestAnalysisLimits
            {
                MaxInputFeatures = analyticsLimits.MaxInputFeatures,
                MaxClusters = analyticsLimits.MaxClusters,
                MaxDbscanEpsMeters = analyticsLimits.MaxDbscanEpsMeters,
                MaxKMeansK = analyticsLimits.MaxKMeansK,
                MaxBufferDistanceMeters = analyticsLimits.MaxBufferDistanceMeters,
                MinDensityCellSizeMeters = analyticsLimits.MinDensityCellSizeMeters,
                MaxDensityCellSizeMeters = analyticsLimits.MaxDensityCellSizeMeters,
                MaxDensityCells = analyticsLimits.MaxDensityCells,
                MaxDWithinDistanceMeters = analyticsLimits.MaxDWithinDistanceMeters,
                MaxH3CellsPerQuery = limits.Query.MaxH3CellsPerQuery,
                MaxSpatialOperations = limits.Query.MaxSpatialOperations,
                MaxJoins = limits.Query.MaxJoins,
                MaxAggregateFigures = analyticsLimits.MaxAggregateFigures,
                MaxAggregateGroups = analyticsLimits.MaxAggregateGroups,
                MaxAggregateHistogramBins = analyticsLimits.MaxAggregateHistogramBins
            },
            Publication = new CapabilityManifestPublicationLimits
            {
                ConfiguredDeployTargetCount = options.ControlPlane.DeployTargets.Count,
                GitOpsManifestExportSupported = true
            },
            Job = new CapabilityManifestJobLimits
            {
                ConfiguredWorkloadCount = options.ControlPlane.ExecutionWorkloads.Count,
                AvailableBackendCount = batchCapabilities.AvailableBackendCount,
                SupportsCancellation = batchCapabilities.SupportsCancellation,
                SupportsProgressPolling = batchCapabilities.SupportsProgressPolling,
                DurableJobRuntimeAvailable = options.DurableJobRuntimeAvailable
            },
            Upload = new CapabilityManifestUploadLimits
            {
                MaxUploadSizeBytes = limits.MaxUploadSizeBytes,
                MaxFileSizeBytes = uploads.MaxFileSizeBytes,
                MaxConcurrentUploads = uploads.MaxConcurrentUploads,
                MaxQueuedUploads = uploads.MaxQueuedUploads,
                MaxSecurityScanSizeBytes = uploadSecurity.MaxSecurityScanSizeBytes
            },
            Streaming = new CapabilityManifestStreamingLimits
            {
                MaxConcurrentSessions = featureStreamOptions.MaxConcurrentSessions,
                MaxBufferPerConnection = featureStreamOptions.MaxBufferPerConnection,
                MaxSubscriptionsPerSession = featureStreamOptions.MaxSubscriptionsPerSession,
                MaxSubscriptionIdLength = featureStreamOptions.MaxSubscriptionIdLength,
                MaxControlFrameBytes = featureStreamOptions.MaxControlFrameBytes,
                CursorRetentionLimit = options.CursorRetentionLimit,
                HeartbeatIntervalSeconds = featureStreamOptions.HeartbeatInterval.TotalSeconds,
                GrpcStreamBatchSize = Math.Max(grpc.StreamBatchSize, 1)
            },
            Edit = new CapabilityManifestEditLimits
            {
                MaxFeaturesPerEdit = limits.Edits.MaxFeaturesPerEdit,
                MaxEditsPerTransaction = limits.Edits.MaxEditsPerTransaction,
                MaxPayloadSizeBytes = limits.Edits.MaxPayloadSize
            },
            Geometry = new CapabilityManifestGeometryLimits
            {
                MaxVerticesPerGeometry = limits.Geometry.MaxVerticesPerGeometry,
                MaxGeometrySizeBytes = limits.Geometry.MaxGeometrySize,
                MaxCoordinatePrecision = limits.Geometry.MaxCoordinatePrecision
            },
            Attachment = new CapabilityManifestAttachmentLimits
            {
                MaxAttachmentsPerFeature = limits.Attachments.MaxAttachmentsPerFeature,
                MaxAttachmentSizeBytes = limits.Attachments.MaxAttachmentSize
            }
        };
    }

    private CapabilityManifestPolicies BuildPolicies(
        LicenseSnapshot snapshot,
        IReadOnlyList<string> callerCapabilities)
    {
        var entitlements = FeatureCatalog.All
            .Select(feature =>
            {
                var decision = entitlementService.CheckEntitlement(feature.Key);
                return new CapabilityManifestEntitlementDecision
                {
                    Key = feature.Key,
                    Active = decision.IsActive,
                    MinimumEdition = feature.MinimumEdition.ToString(),
                    ReasonCode = decision.IsActive ? null : ResolveEntitlementReasonCode(snapshot, decision)
                };
            })
            .ToArray();

        return new CapabilityManifestPolicies
        {
            CurrentEdition = snapshot.Edition.ToString(),
            LicenseValidationState = snapshot.ValidationState.ToString(),
            LicenseValid = snapshot.IsValid,
            CallerCapabilities = callerCapabilities
                .Order(StringComparer.Ordinal)
                .ToArray(),
            Entitlements = entitlements,
            AuthorizationNotice = AuthorizationNotice
        };
    }

    private static CapabilityManifestLink[] BuildLinks()
        =>
        [
            new CapabilityManifestLink
            {
                Rel = "self",
                Href = "/api/v1/capabilities/manifest",
                Type = CapabilityManifestConstants.ManifestContentType
            },
            new CapabilityManifestLink
            {
                Rel = "feature-streaming-capabilities",
                Href = "/api/v1/streaming/features/capabilities",
                Type = CapabilityManifestConstants.JsonContentType
            },
            new CapabilityManifestLink
            {
                Rel = "admin-capabilities",
                Href = "/api/v1/admin/capabilities",
                Type = CapabilityManifestConstants.JsonContentType
            }
        ];

    // H3 aggregation needs h3_postgis in the primary database. Null means the probe could not answer:
    // this store has no checker, or the database was unreachable (the H3 endpoints answer 503 meanwhile).
    private async Task<bool?> ResolveH3AvailabilityAsync(CancellationToken cancellationToken)
    {
        var checker = h3CapabilityCheckers.FirstOrDefault();
        return checker is null
            ? null
            : await checker.IsH3AvailableAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<BatchCapabilitySummary> ResolveBatchCapabilitiesAsync(CancellationToken cancellationToken)
    {
        var backends = runtimeInventory.BatchBackends;
        if (backends.Count == 0)
        {
            return new BatchCapabilitySummary(0, false, false);
        }

        var available = 0;
        var supportsCancellation = false;
        var supportsProgressPolling = false;
        foreach (var backend in backends)
        {
            try
            {
                var capabilities = await backend.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
                available++;
                supportsCancellation |= capabilities.SupportsCancellation;
                supportsProgressPolling |= capabilities.SupportsProgressPolling;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Intentional broad catch: per-backend loop probing capabilities; one
                // backend's failure must not abort probing the remaining backends.
                CapabilityManifestLog.BatchCapabilityProbeFailed(logger, backend.BackendName, ex);
            }
        }

        return new BatchCapabilitySummary(available, supportsCancellation, supportsProgressPolling);
    }

    private async Task<OperationCapabilitySummary> ResolveOperationCapabilitiesAsync(
        string? environment,
        CancellationToken cancellationToken)
    {
        var claims = new List<RollbackTargetClaim>();
        var configuredTargets = options.ControlPlane.DeployTargets;
        if (configuredTargets.Count == 0)
        {
            return Summary(claims);
        }

        var backends = runtimeInventory.DeployBackends.ToDictionary(
            backend => (backend.BackendName, backend.TargetKind),
            backend => backend,
            EqualityComparer<(string Backend, DeployTargetKind TargetKind)>.Default);

        foreach (var target in configuredTargets)
        {
            if (!string.IsNullOrWhiteSpace(environment)
                && !string.Equals(target.Environment, environment, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!backends.TryGetValue((target.Backend, target.TargetKind), out var backend))
            {
                claims.Add(new RollbackTargetClaim(
                    target.TargetId,
                    target.Backend,
                    "missing-backend",
                    Executable: false,
                    RollbackBackendMissing));
                continue;
            }

            bool supportsRollback;
            try
            {
                var capabilities = await backend.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
                supportsRollback = capabilities.SupportsRollback;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CapabilityManifestLog.DeployCapabilityProbeFailed(logger, backend.BackendName, ex);
                claims.Add(new RollbackTargetClaim(
                    target.TargetId,
                    target.Backend,
                    "probe-failed",
                    Executable: false,
                    RollbackBackendProbeFailed));
                continue;
            }

            if (!supportsRollback)
            {
                claims.Add(new RollbackTargetClaim(
                    target.TargetId,
                    target.Backend,
                    "handoff",
                    Executable: false,
                    RollbackHandoffOnly));
                continue;
            }

            if (!await HasRestorablePriorRevisionAsync(target.TargetId, cancellationToken).ConfigureAwait(false))
            {
                claims.Add(new RollbackTargetClaim(
                    target.TargetId,
                    target.Backend,
                    "no-prior-revision",
                    Executable: false,
                    RollbackPriorRevisionMissing));
                continue;
            }

            claims.Add(new RollbackTargetClaim(
                target.TargetId,
                target.Backend,
                "executable",
                Executable: true,
                RollbackExecutable));
        }

        return Summary(claims);
    }

    private OperationCapabilitySummary Summary(List<RollbackTargetClaim> claims)
        => new(
            runtimeInventory.HasDurableOperationStore,
            runtimeInventory.HasAutonomyPolicyStore,
            claims.Exists(static claim => claim.Executable),
            claims);

    private async Task<bool> HasRestorablePriorRevisionAsync(string targetId, CancellationToken cancellationToken)
    {
        foreach (var store in runtimeInventory.WorkflowOperationStores)
        {
            WorkflowOperationRecord? deploy;
            try
            {
                deploy = await store.GetMostRecentSucceededDeployByTargetAsync(targetId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CapabilityManifestLog.DeployCapabilityProbeFailed(logger, targetId, ex);
                return false;
            }

            if (deploy?.Deploy?.Protection is not { } protection
                || string.IsNullOrWhiteSpace(protection.PreviousRevision))
            {
                continue;
            }

            if (protection.Phase is DeployProtectionPhase.Observing
                or DeployProtectionPhase.Protected
                or DeployProtectionPhase.Recovering)
            {
                return true;
            }
        }

        return false;
    }

    private CapabilityManifestCapability BuildBackgroundImportCapability(CapabilityPolicyContext context)
    {
        var runner = options.BackgroundImportRunner;
        var capability = Capability(
            BackgroundImportCapabilityId,
            "import",
            context,
            configured: runner?.AcceptsBackgroundImports ?? false,
            unavailableReasonOverride: runner is null
                ? CapabilityReasonCodes.DependencyUnavailable
                : runner.UnavailableReason,
            entitlementKey: "import.file",
            policyCapability: "metadata.write");
        return capability with
        {
            Runner = runner is { AcceptsBackgroundImports: true }
                ? runner.Runner
                : Honua.Core.Features.FileImport.Domain.ImportJobRunners.Unavailable,
        };
    }

    private async Task<CapabilityManifestCapability> BuildObjectStoreImportCapabilityAsync(
        CapabilityPolicyContext context,
        CancellationToken cancellationToken)
    {
        var configured = options.ObjectStoreImport is { } availability
            && await availability.IsConfiguredAsync(cancellationToken).ConfigureAwait(false);
        var capability = Capability(
            ObjectStoreImportCapabilityId,
            "import",
            context,
            configured: configured,
            entitlementKey: "import.file",
            policyCapability: "metadata.write");
        return capability with { Schemes = ["s3"] };
    }

    // Figure batches are computed by the PostGIS feature store's statistics and bin queries.
    private CapabilityManifestCapability BuildAggregateCapability(CapabilityPolicyContext context)
    {
        var postgis = runtimeInventory.FeatureDataProviders.Contains(DataProviderNames.Postgis);
        return Capability(
            AggregateCapabilityId,
            "query",
            context,
            configured: postgis,
            unavailableReasonOverride: postgis ? null : CapabilityReasonCodes.DependencyUnavailable);
    }

    private async Task<CapabilityManifestCapability> BuildTravelTimeAreasCapabilityAsync(
        CapabilityPolicyContext context,
        CancellationToken cancellationToken)
    {
        var networkAvailable = await runtimeInventory.AreTravelTimeAreasAvailableAsync(cancellationToken).ConfigureAwait(false);
        return Capability(
            TravelTimeAreasCapabilityId,
            "routing",
            context,
            configured: networkAvailable,
            unavailableReasonOverride: networkAvailable ? null : CapabilityReasonCodes.DependencyUnavailable,
            entitlementKey: "routing.solve");
    }

    private static CapabilityManifestCapability[] StampRollbackTargets(
        CapabilityManifestCapability[] capabilities,
        OperationCapabilitySummary summary,
        CapabilityPolicyContext context)
    {
        var discloseTargets = context.Authenticated
            && (context.CallerCapabilities.Contains("deploy.rollback")
                || context.CallerCapabilities.Contains("admin.rbac.write"));
        var targets = discloseTargets
            ? summary.RollbackTargets
                .Select(static claim => new CapabilityManifestRollbackTarget
                {
                    TargetId = claim.TargetId,
                    Backend = claim.Backend,
                    State = claim.State,
                    Executable = claim.Executable,
                    ReasonCode = claim.ReasonCode
                })
                .ToArray()
            : null;

        for (var index = 0; index < capabilities.Length; index++)
        {
            if (!string.Equals(capabilities[index].Id, "deploy.rollback", StringComparison.Ordinal))
            {
                continue;
            }

            var reason = capabilities[index].ReasonCode;
            if (summary.HasDurableOperationStore
                && !summary.AnyExecutableRollbackTarget
                && (reason is null || reason == CapabilityReasonCodes.DisabledByConfiguration))
            {
                reason = RollbackNoExecutableTarget;
            }

            capabilities[index] = capabilities[index] with
            {
                RollbackTargets = targets,
                ReasonCode = reason
            };
        }

        return capabilities;
    }

    private bool IsFieldCollectionSyncSupported()
        => runtimeInventory.HasFieldCollectionSyncStore;

    private bool ResolveWorkspaceAvailability(
        ClaimsPrincipal principal,
        string? workspaceId,
        bool authenticated)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            return true;
        }

        if (!authenticated)
        {
            return false;
        }

        if (HasAdminRole(principal))
        {
            return true;
        }

        var workspaceClaimType = options.Rbac.WorkspaceScopeClaimType;
        return principal.Claims.Any(claim =>
            string.Equals(claim.Type, workspaceClaimType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(claim.Value, workspaceId, StringComparison.Ordinal));
    }

    private bool HasAdminRole(ClaimsPrincipal principal)
        => RbacRoleClaims.IsAdmin(
            principal,
            options.Rbac,
            entitlementService.GetSnapshot());

    private static bool HasPolicyCapability(CapabilityPolicyContext context, string capability)
    {
        if (!context.Authenticated)
        {
            return false;
        }

        return context.CallerCapabilities.Contains(capability);
    }

    private static string[] ResolveRequiredEntitlementKeys(string? entitlementKey, string[]? entitlementKeys)
    {
        if (entitlementKeys is { Length: > 0 })
        {
            return entitlementKeys;
        }

        return entitlementKey is null ? [] : [entitlementKey];
    }

    private static string? ResolveMinimumEdition(string[] entitlementKeys)
    {
        HonuaEdition? minimumEdition = null;
        foreach (var entitlementKey in entitlementKeys)
        {
            var capability = CapabilityKeyCatalog.All.FirstOrDefault(item =>
                string.Equals(item.Key, entitlementKey, StringComparison.OrdinalIgnoreCase));
            if (capability is null)
            {
                continue;
            }

            if (!minimumEdition.HasValue || capability.Edition > minimumEdition.Value)
            {
                minimumEdition = capability.Edition;
            }
        }

        return minimumEdition?.ToString();
    }

    private static string ResolveEntitlementReasonCode(
        LicenseSnapshot snapshot,
        LicenseEntitlementDecision decision)
    {
        if (snapshot.ValidationState != LicenseValidationState.Valid)
        {
            return CapabilityReasonCodes.LicenseRequired;
        }

        if (decision.RequiredEdition.HasValue && snapshot.Edition < decision.RequiredEdition.Value)
        {
            return CapabilityReasonCodes.LicenseRequired;
        }

        return CapabilityReasonCodes.EntitlementInactive;
    }

    private static string ToWireValue(MetadataV2StorageType value)
        => value switch
        {
            MetadataV2StorageType.RelationalTable => "relational-table",
            MetadataV2StorageType.SqlView => "sql-view",
            MetadataV2StorageType.SqlQuery => "sql-query",
            MetadataV2StorageType.GeoPackageTable => "geopackage-table",
            MetadataV2StorageType.GeoJson => "geojson",
            MetadataV2StorageType.GeoParquet => "geoparquet",
            MetadataV2StorageType.Arrow => "arrow",
            MetadataV2StorageType.CloudOptimizedGeoTiff => "cloud-optimized-geotiff",
            MetadataV2StorageType.Zarr => "zarr",
            MetadataV2StorageType.NetCdf => "netcdf",
            MetadataV2StorageType.MbTiles => "mbtiles",
            MetadataV2StorageType.PmTiles => "pmtiles",
            MetadataV2StorageType.TileCache => "tile-cache",
            MetadataV2StorageType.ObjectPrefix => "object-prefix",
            MetadataV2StorageType.ExternalApi => "external-api",
            MetadataV2StorageType.StacAsset => "stac-asset",
            _ => value.ToString()
        };

    private static string ToWireValue(MetadataV2LayerType value)
        => value switch
        {
            MetadataV2LayerType.OgcCollection => "ogc-collection",
            MetadataV2LayerType.WfsFeatureType => "wfs-feature-type",
            MetadataV2LayerType.WmsLayer => "wms-layer",
            MetadataV2LayerType.WmtsLayer => "wmts-layer",
            MetadataV2LayerType.EsriFeatureLayer => "esri-feature-layer",
            MetadataV2LayerType.EsriMapLayer => "esri-map-layer",
            MetadataV2LayerType.EsriImageLayer => "esri-image-layer",
            MetadataV2LayerType.EsriVectorTileLayer => "esri-vector-tile-layer",
            MetadataV2LayerType.StacCollection => "stac-collection",
            MetadataV2LayerType.DcatDistribution => "dcat-distribution",
            MetadataV2LayerType.OgcRecord => "ogc-record",
            MetadataV2LayerType.ODataEntitySet => "odata-entity-set",
            MetadataV2LayerType.SensorThingsDatastream => "sensorthings-datastream",
            MetadataV2LayerType.Custom => "custom",
            _ => value.ToString()
        };

    private static string ToWireValue(ClientCertificateAuthenticationMode mode)
        => mode switch
        {
            ClientCertificateAuthenticationMode.Disabled => "disabled",
            ClientCertificateAuthenticationMode.Optional => "optional",
            ClientCertificateAuthenticationMode.RequiredForNative => "required-for-native",
            ClientCertificateAuthenticationMode.RequiredForAdmin => "required-for-admin",
            ClientCertificateAuthenticationMode.RequiredForEnvironment => "required-for-environment",
            _ => mode.ToString()
        };

    private sealed record ManifestCapabilitySpec
    {
        public static ManifestCapabilitySpec Default { get; } = new();

        public bool Supported { get; init; } = true;

        public bool Configured { get; init; } = true;

        public string? UnavailableReason { get; init; }

        public string? EntitlementKey { get; init; }

        public string[]? EntitlementKeys { get; init; }

        public string? PolicyCapability { get; init; }

        public bool RequiresAuthentication { get; init; }

        public bool RequiresEnvironment { get; init; }

        public bool RequiresWorkspace { get; init; }

        public bool RequiresDurableJobStore { get; init; }
    }

    private sealed record CapabilityPolicyContext(
        LicenseSnapshot LicenseSnapshot,
        HashSet<string> CallerCapabilities,
        bool Authenticated,
        bool EnvironmentAvailable,
        bool WorkspaceAvailable,
        string? WorkspaceId);

    private readonly record struct BatchCapabilitySummary(
        int AvailableBackendCount,
        bool SupportsCancellation,
        bool SupportsProgressPolling);

    internal const string OperationsProposalsCapabilityId = CapabilityUnavailableCodes.ControlPlaneProposalsCapability;

    private const string RollbackExecutable = "rollback.executable";
    private const string RollbackHandoffOnly = "rollback.handoff-only";
    private const string RollbackBackendMissing = "rollback.backend-missing";
    private const string RollbackBackendProbeFailed = "rollback.backend-probe-failed";
    private const string RollbackPriorRevisionMissing = "rollback.prior-revision-missing";
    private const string RollbackNoExecutableTarget = "rollback.no-executable-target";

    private readonly record struct RollbackTargetClaim(
        string TargetId,
        string Backend,
        string State,
        bool Executable,
        string ReasonCode);

    private readonly record struct OperationCapabilitySummary(
        bool HasDurableOperationStore,
        bool HasAutonomyPolicyStore,
        bool AnyExecutableRollbackTarget,
        IReadOnlyList<RollbackTargetClaim> RollbackTargets);
}

internal static class CapabilityReasonCodes
{
    public const string Unsupported = "unsupported";
    public const string DisabledByConfiguration = "disabled-by-configuration";

    public const string DeploymentProfileExcluded = "deployment-profile-excluded";
    public const string LicenseRequired = "license-required";
    public const string EntitlementInactive = "entitlement-inactive";
    public const string InsufficientPolicy = "insufficient-policy";
    public const string EnvironmentUnavailable = "environment-unavailable";
    public const string WorkspaceScopeRequired = "workspace-scope-required";

    // A missing required dependency reads as degraded, not as an available capability whose operations return 503.
    public const string DependencyUnavailable = Core.Features.Capabilities.CapabilityUnavailableCodes.ErrorCode;
}

internal static partial class CapabilityManifestLog
{
    [LoggerMessage(
        EventId = 8720,
        Level = LogLevel.Information,
        Message = "Capability manifest generated. TenantSource={TenantSource} EnvironmentRequested={EnvironmentRequested} WorkspaceRequested={WorkspaceRequested} Authenticated={Authenticated} CapabilityCount={CapabilityCount} UnavailableCount={UnavailableCount}")]
    public static partial void ManifestGenerated(
        ILogger logger,
        string tenantSource,
        bool environmentRequested,
        bool workspaceRequested,
        bool authenticated,
        int capabilityCount,
        int unavailableCount);

    [LoggerMessage(
        EventId = 8721,
        Level = LogLevel.Warning,
        Message = "Capability manifest environment snapshot lookup failed. Environment={Environment}")]
    public static partial void EnvironmentSnapshotFailed(
        ILogger logger,
        string environment,
        Exception exception);

    [LoggerMessage(
        EventId = 8722,
        Level = LogLevel.Warning,
        Message = "Capability manifest batch backend capability probe failed. Backend={Backend}")]
    public static partial void BatchCapabilityProbeFailed(
        ILogger logger,
        string backend,
        Exception exception);

    [LoggerMessage(
        EventId = 8723,
        Level = LogLevel.Warning,
        Message = "Capability manifest deploy backend capability probe failed. Backend={Backend}")]
    public static partial void DeployCapabilityProbeFailed(
        ILogger logger,
        string backend,
        Exception exception);
}
