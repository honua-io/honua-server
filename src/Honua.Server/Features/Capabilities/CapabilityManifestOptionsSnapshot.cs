// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp;
using Honua.Core.Configuration;
using Honua.Core.Features.ObjectStorage;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.ControlPlane;
using Honua.Import.FileImport;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Capabilities.Models;
using Honua.Server.Features.Protocols.Grpc;
using Honua.Server.Features.Streaming;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Capabilities;

internal sealed class CapabilityManifestOptionsSnapshot
{
    public CapabilityManifestOptionsSnapshot(
        IOptions<LimitsOptions> limitsOptions,
        IOptions<FeatureStreamOptions> streamOptions,
        RealtimeCapabilityLimits realtimeLimits,
        IOptions<ClientCertificateAuthenticationOptions> clientCertificateOptions,
        IOptions<ControlPlaneOptions> controlPlaneOptions,
        IOptions<FileUploadOptions> fileUploadOptions,
        IOptions<FileUploadSecurityOptions> fileUploadSecurityOptions,
        IOptions<GrpcOptions> grpcOptions,
        IOptions<AlertOptions> alertOptions,
        IOptions<RbacOptions> rbacOptions,
        IOptions<CapabilityFlagOptions> capabilityFlagOptions,
        IOptions<CapabilityManifestFeatureOptions> manifestFeatureOptions,
        IOptions<TenantSchemaOptions> tenantSchemaOptions,
        IOptions<TenantContextOptions> tenantContextOptions,
        DeploymentCapabilityProfile deploymentProfile,
        DeploymentIdentity deploymentIdentity,
        IExecutionJobStore? executionJobStore = null,
        IJobQueue? jobQueue = null,
        Honua.Core.Features.FileImport.Abstractions.IBackgroundImportRunnerInfo? backgroundImportRunner = null,
        ObjectStoreImportAvailability? objectStoreImport = null,
        IOperationProposalStore? proposalStore = null)
    {
        BackgroundImportRunner = backgroundImportRunner;
        ObjectStoreImport = objectStoreImport;
        ArgumentNullException.ThrowIfNull(limitsOptions);
        ArgumentNullException.ThrowIfNull(streamOptions);
        ArgumentNullException.ThrowIfNull(realtimeLimits);
        ArgumentNullException.ThrowIfNull(clientCertificateOptions);
        ArgumentNullException.ThrowIfNull(controlPlaneOptions);
        ArgumentNullException.ThrowIfNull(fileUploadOptions);
        ArgumentNullException.ThrowIfNull(fileUploadSecurityOptions);
        ArgumentNullException.ThrowIfNull(grpcOptions);
        ArgumentNullException.ThrowIfNull(alertOptions);
        ArgumentNullException.ThrowIfNull(rbacOptions);
        ArgumentNullException.ThrowIfNull(capabilityFlagOptions);
        ArgumentNullException.ThrowIfNull(manifestFeatureOptions);
        ArgumentNullException.ThrowIfNull(tenantSchemaOptions);
        ArgumentNullException.ThrowIfNull(tenantContextOptions);
        ArgumentNullException.ThrowIfNull(deploymentProfile);
        ArgumentNullException.ThrowIfNull(deploymentIdentity);

        _configuredLimits = limitsOptions.Value;
        Streaming = streamOptions.Value;
        CursorRetentionLimit = realtimeLimits.CursorRetentionLimit;
        ClientCertificate = clientCertificateOptions.Value;
        ControlPlane = controlPlaneOptions.Value;
        FileUpload = fileUploadOptions.Value;
        FileUploadSecurity = fileUploadSecurityOptions.Value;
        Grpc = grpcOptions.Value;
        Alerts = alertOptions.Value;
        Rbac = rbacOptions.Value;
        ExperimentalCapabilityFlags = capabilityFlagOptions.Value;
        ManifestFromRegistry = manifestFeatureOptions.Value.FromRegistry;
        TenantSchemaRoutingEnabled = tenantSchemaOptions.Value.Enabled;
        TenantContextEnabled = tenantContextOptions.Value.Enabled;
        DurableJobRuntimeAvailable = executionJobStore is not null && jobQueue is not null;
        ProposalStoreAvailable = UnavailableOperationProposalStore.IsDurable(proposalStore);
        DeploymentIdentity = deploymentIdentity;
        DeploymentProfile = new CapabilityManifestDeploymentProfile
        {
            Configured = deploymentProfile.IsConfigured,
            SchemaVersion = deploymentProfile.SchemaVersion,
            EnabledCapabilities = deploymentProfile.EnabledCapabilities.ToArray()
        };
    }

    public ServerSurfacePlaneSelection SurfacePlane { get; private set; } = ServerSurfacePlaneSelection.All;

    public IReadOnlySet<string> EnabledProtocolModules { get; private set; } =
        Honua.Infrastructure.Hosting.ProtocolProfile.CompiledModules;

    public bool McpEnabled { get; private set; } = true;

    public bool PortalSharingReadSurfaceEnabled { get; private set; } = true;

    internal void ApplyRuntimeProtocols(IConfiguration configuration, McpOptions? mcpOptions)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        SurfacePlane = ServerSurfacePlaneSelection.Resolve(configuration);
        EnabledProtocolModules = Honua.Infrastructure.Hosting.ProtocolProfile.ResolveEnabledModules(configuration);
        McpEnabled = SurfacePlane.IncludesAdmin && (mcpOptions?.Enabled ?? McpOptions.IsEnabled(configuration));
        PortalSharingReadSurfaceEnabled = configuration.GetValue("Sharing:ReadSurface:Enabled", true);
    }

    public bool IsProtocolModuleEnabled(string module) => EnabledProtocolModules.Contains(module);

    public bool IsCapabilityEnabledByProtocols(string capabilityId)
    {
        if (!Honua.Infrastructure.Hosting.ProtocolProfile.IsCapabilityEnabled(EnabledProtocolModules, capabilityId))
        {
            return false;
        }

        if (!IsCapabilityEnabledOnPlane(capabilityId))
        {
            return false;
        }

        return !string.Equals(capabilityId, "transport.mcp", StringComparison.Ordinal) || McpEnabled;
    }

    private bool IsCapabilityEnabledOnPlane(string capabilityId) => capabilityId switch
    {
        "transport.mcp" or "scene.bim-ingest" or "scene.pointcloud-ingest" => SurfacePlane.IncludesAdmin,
        "transport.grpc" or "transport.grpc-web" or "transport.native-grpc" => true,
        _ when Honua.Infrastructure.Hosting.ProtocolProfile.ModuleForCapability(capabilityId) is not null =>
            SurfacePlane.IncludesPublic,
        _ => true
    };

    public Honua.Core.Features.FileImport.Abstractions.IBackgroundImportRunnerInfo? BackgroundImportRunner { get; }

    public ObjectStoreImportAvailability? ObjectStoreImport { get; }

    private readonly LimitsOptions _configuredLimits;
    private EffectiveLimits? _effectiveLimits;

    public LimitsOptions Limits => _effectiveLimits?.Current ?? _configuredLimits;

    internal void ApplyEffectiveLimits(EffectiveLimits? effectiveLimits) => _effectiveLimits = effectiveLimits;

    public ImportLimits ImportLimits { get; private set; } = ImportLimits.Default;

    internal void ApplyImportLimits(ImportLimits? importLimits) => ImportLimits = importLimits ?? ImportLimits.Default;

    public FeatureStreamOptions Streaming { get; }

    public int CursorRetentionLimit { get; }

    public ClientCertificateAuthenticationOptions ClientCertificate { get; }

    public ControlPlaneOptions ControlPlane { get; }

    public FileUploadOptions FileUpload { get; }

    public FileUploadSecurityOptions FileUploadSecurity { get; }

    public GrpcOptions Grpc { get; }

    public AlertOptions Alerts { get; }

    public RbacOptions Rbac { get; }

    public CapabilityFlagOptions ExperimentalCapabilityFlags { get; }

    public bool ManifestFromRegistry { get; }

    public bool TenantSchemaRoutingEnabled { get; }

    public bool TenantContextEnabled { get; }

    // jobs.runner is advertised only when both the durable store and a runnable queue exist, because a store without a queue would persist submissions that never drain.
    public bool DurableJobRuntimeAvailable { get; }

    // The proposal store is composed separately from the job store and queue, so it is reported on its own.
    public bool ProposalStoreAvailable { get; }

    public CapabilityManifestDeploymentProfile DeploymentProfile { get; }

    public DeploymentIdentity DeploymentIdentity { get; }

    private CapabilityManifestTransports? _cachedTransports;
    private CapabilityManifestServerInfo? _cachedServerInfo;
    private string[]? _cachedInstalledProviders;

    internal CapabilityManifestTransports GetOrCreateTransports(Func<CapabilityManifestTransports> factory)
        => _cachedTransports ??= factory();

    internal CapabilityManifestServerInfo GetOrCreateServerInfo(string environmentName, Func<CapabilityManifestServerInfo> factory)
    {
        var existing = _cachedServerInfo;
        if (existing is not null && string.Equals(existing.DeploymentEnvironment, environmentName, StringComparison.Ordinal))
        {
            return existing;
        }

        var created = factory();
        _cachedServerInfo = created;
        return created;
    }

    internal string[] GetOrCreateInstalledProviders(Func<string[]> factory)
        => _cachedInstalledProviders ??= factory();
}
