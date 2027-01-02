// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Mobile.FieldCollection.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Plugins.Abstractions;
using Honua.Routing.Features.Routing;

namespace Honua.Server.Features.Capabilities;

// Collaborators a host may not register; each is null when absent.
internal sealed class CapabilityManifestOptionalServices(
    IFeatureLockService? featureLockService = null,
    ConsolePersistenceNotice? consolePersistence = null,
    TravelTimeAreaService? travelTimeAreas = null)
{
    public IFeatureLockService? FeatureLockService { get; } = featureLockService;

    public ConsolePersistenceNotice? ConsolePersistence { get; } = consolePersistence;

    public TravelTimeAreaService? TravelTimeAreas { get; } = travelTimeAreas;
}

internal sealed class CapabilityManifestRuntimeInventory(
    IEnumerable<IBatchComputeBackend> batchBackends,
    IEnumerable<IDeployBackend> deployBackends,
    IEnumerable<IWorkflowOperationStore> workflowOperationStores,
    IEnumerable<IOpsAutonomyPolicyStore> opsAutonomyPolicyStores,
    IEnumerable<IFieldCollectionSyncStore> fieldCollectionSyncStores,
    IEnumerable<IFeatureDataProvider> featureDataProviders,
    IEnumerable<IFeatureLockAuthorizer> featureLockAuthorizers,
    IWebHostEnvironment hostEnvironment,
    IServiceProviderIsService serviceInventory,
    IFeatureOutputFormatRegistry outputFormats,
    ManifestRoutedCapabilityIndex routedCapabilities,
    CapabilityManifestOptionalServices optionalServices)
{
    public ManifestRoutedCapabilityIndex RoutedCapabilities { get; } = routedCapabilities;

    public IReadOnlyList<IBatchComputeBackend> BatchBackends { get; } = batchBackends.ToArray();

    public IReadOnlyList<IDeployBackend> DeployBackends { get; } = deployBackends.ToArray();

    public IReadOnlyList<IWorkflowOperationStore> WorkflowOperationStores { get; } = workflowOperationStores.ToArray();

    public bool HasDurableOperationStore => WorkflowOperationStores.Count > 0;

    public bool HasAutonomyPolicyStore { get; } = opsAutonomyPolicyStores.Any();

    public bool HasFieldCollectionSyncStore { get; } = fieldCollectionSyncStores.Any();

    public bool HasSharedFeatureLockStore { get; } = optionalServices.FeatureLockService
        is Collaboration.FeatureLocks.PostgresFeatureLockService;

    public bool HasDurableConsoleContent { get; } = optionalServices.ConsolePersistence?.Durable == true;

    public bool FeatureLockAuthorizerConfigured { get; } = featureLockAuthorizers
        .Any(static authorizer => authorizer is not Collaboration.FeatureLocks.FailClosedFeatureLockAuthorizer);

    public IReadOnlySet<string> FeatureDataProviders { get; } = featureDataProviders
        .Select(static provider => provider.ProviderName)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public string EnvironmentName { get; } = hostEnvironment.EnvironmentName;

    public bool HasFileImportService { get; } = serviceInventory.IsService(typeof(IFileImportService));

    public async Task<bool> AreTravelTimeAreasAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            return optionalServices.TravelTimeAreas is { } travelTimeAreas
                && (await travelTimeAreas.DescribeAsync(cancellationToken).ConfigureAwait(false)).Available;
        }
        catch (ServiceUnavailableException)
        {
            return false;
        }
    }

    public IReadOnlyCollection<PluginOutputFormatDescriptor> ActiveOutputFormats => outputFormats.HasFormats
        ? outputFormats.AdvertisedFormats : [];
}
