// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<IResult> HandleGetServiceMetadata(HttpContext context)
    {
        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.ServiceMetadata, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var requestedFormat = context.Request.Query.TryGetValue("f", out var formatValue)
            ? formatValue.ToString()
            : null;

        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out string? serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var effectiveLimits = EffectiveLimits.For(context.RequestServices);
        ILoggerFactory loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        ILogger logger = loggerFactory.CreateLogger("Honua.Server.FeatureServerEndpoints");

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId!,
            context,
            logger,
            cancellationToken).ConfigureAwait(false);
        if (!serviceValidationResult.IsValid)
        {
            return serviceValidationResult.ErrorResult!;
        }

        // Validate output format only after the service is confirmed to exist, so a
        // missing service returns 404 rather than a misleading 400 (e.g. f=html).
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        var service = serviceValidationResult.Service!;

        // Materialize the visible publications/resources for this service. We need both
        // the policy-aware filter (deny anonymous/forbidden callers) and the metadata
        // builder's view to operate on the same set.
        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var allPairs = GetRoutableFeaturePublicationsV2(service, snapshot, context)
            .Where(static pair => pair.Publication.IsAdvertised())
            .ToArray();

        if (RequiresDefaultMetadataAuthenticationV2(
                context,
                service.AccessPolicy is not null,
                allPairs.Any(pair => pair.Resource.AccessPolicy is not null)))
        {
            return StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage);
        }

        var (visiblePairs, accessError) = await AccessPolicyHelpers.FilterAccessibleResourcesAsync(
            context,
            allPairs,
            static pair => pair.Resource,
            service,
            AuthorizationOperation.Metadata,
            cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        return await GetServiceMetadataAsync(
            context,
            service,
            visiblePairs,
            snapshot,
            effectiveLimits.Query,
            logger,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> GetServiceMetadataAsync(
        HttpContext context,
        MetadataV2Service service,
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        MetadataV2GraphSnapshot snapshot,
        QueryLimits limits,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            FeatureServerLog.ServiceMetadataRequested(logger, service.Metadata.Name);

            var cacheInput = await BuildServiceMetadataCacheInputAsync(
                context,
                new ServiceMetadataBuildContext
                {
                    Service = service,
                    Publications = publications,
                    Snapshot = snapshot,
                    Limits = limits
                },
                cancellationToken).ConfigureAwait(false);

            var result = await MetadataDocumentByteCache.GetOrBuildJsonAsync(
                context,
                CreateServiceMetadataCacheRequest(cacheInput, context, cancellationToken).IndentedWhenRequested(context)).ConfigureAwait(false);

            FeatureServerLog.ServiceMetadataReturned(logger, service.Metadata.Name, cacheInput.Publications.Count);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FeatureServerLog.ServiceMetadataFailed(logger, service.Metadata.Name, ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Service metadata retrieval failed");
        }
    }

    // The experimental VersionManagementServer gate does not disable FeatureServer gdbVersion queries or replication.
    internal static bool IsBranchVersioningAvailable(HttpContext context)
    {
        // Resolve defensively: the IVersionManager registration constructs a provider-specific manager
        // (e.g. PostgresVersionManager) that itself depends on IDatabaseConnectionProvider. When that
        // dependency is absent — read-only/non-database test hosts or providers without a connection
        // provider — the factory throws rather than returning null. Treat any resolution failure as
        // "versioning unavailable" so the DEFAULT (non-versioned) metadata stays byte-identical.
        IVersionManager? versionManager;
        try
        {
            versionManager = context.RequestServices.GetService<IVersionManager>();
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        if (versionManager is not { SupportsVersioning: true })
        {
            return false;
        }

        return Honua.Infrastructure.Licensing.LicenseGate.IsEntitlementActive(
            context.RequestServices, FeatureCatalog.BranchVersioningKey);
    }

    internal static bool IsVersionManagementAvailable(HttpContext context, bool branchVersioningAvailable)
        => branchVersioningAvailable && CapabilityFlagOptions.IsExperimentalEnabled(
            context.RequestServices.GetRequiredService<IConfiguration>(), "versioning.branch");

    private static async Task<IResult> HandleLayerMetadata(HttpContext context)
    {
        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.LayerMetadata, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var requestedFormat = context.Request.Query.TryGetValue("f", out var formatValue)
            ? formatValue.ToString()
            : null;
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        if (!TryParseBoolValue(ToCaseInsensitiveDictionary(context.Request.Query), "returnDomainNames", false, out _, out var domainNamesError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [domainNamesError ?? "returnDomainNames must be a boolean."]);
        }

        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out string? serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var layerError = RouteValidationHelpers.ValidateLayerId(context, out int layerId);
        if (layerError is not null)
        {
            return layerError;
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var effectiveLimits = EffectiveLimits.For(context.RequestServices);
        ILoggerFactory loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        ILogger logger = loggerFactory.CreateLogger("Honua.Server.FeatureServerEndpoints");

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId!,
            layerId,
            context,
            logger,
            cancellationToken).ConfigureAwait(false);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var publication = validationResult.Publication!;
        var resource = validationResult.Resource!;
        if (RequiresDefaultMetadataAuthenticationV2(
                context,
                service.AccessPolicy is not null,
                resource.AccessPolicy is not null))
        {
            return StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage);
        }

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Metadata, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        return await FetchLayerMetadataAsync(
            context,
            serviceId!,
            service,
            publication,
            resource,
            snapshot,
            effectiveLimits.Query,
            logger,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> FetchLayerMetadataAsync(
        HttpContext context,
        string serviceId,
        MetadataV2Service service,
        MetadataV2Layer publication,
        MetadataV2Object resource,
        MetadataV2GraphSnapshot snapshot,
        QueryLimits limits,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolvedLayerId = publication.LayerIndex
                ?? snapshot.ResolveStorageLayerId(resource)
                ?? -1;
            FeatureServerLog.LayerMetadataRequested(logger, serviceId, resolvedLayerId);

            var featureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
            var extrusionValidationErrors = ValidateExtrusionInfoV2(resource, out var extrusionInfo);
            if (extrusionValidationErrors.Count > 0)
            {
                return StandardErrorHelpers.CreateUnprocessableEntity(
                    context,
                    "Layer extrusion metadata is invalid.",
                    extrusionValidationErrors);
            }

            var schemaResource = await HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
            var metadataResource = await ResolveAuthorizedRelationshipsResourceAsync(
                context,
                new RelationshipAccessContext
                {
                    Service = service,
                    SchemaResource = schemaResource,
                    Snapshot = snapshot
                },
                cancellationToken).ConfigureAwait(false);

            var cacheInput = await BuildLayerMetadataCacheInputAsync(
                context,
                new LayerMetadataInputContext
                {
                    Snapshot = snapshot,
                    Service = service,
                    Publication = publication,
                    Resource = resource,
                    SchemaResource = schemaResource,
                    MetadataResource = metadataResource,
                    Limits = limits,
                    FeatureReader = featureReader
                },
                cancellationToken).ConfigureAwait(false);

            var result = await MetadataDocumentByteCache.GetOrBuildJsonAsync(
                context,
                CreateLayerMetadataCacheRequest(
                    new LayerMetadataBuildArgs
                    {
                        CacheInput = cacheInput,
                        Resource = resource,
                        MetadataResource = metadataResource,
                        ExtrusionInfo = extrusionInfo,
                        Services = context.RequestServices,
                        CancellationToken = cancellationToken
                    }).IndentedWhenRequested(context)).ConfigureAwait(false);

            FeatureServerLog.LayerMetadataReturned(logger, serviceId, resolvedLayerId, resource.Metadata.Name);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var resolvedLayerId = publication.LayerIndex
                ?? snapshot.ResolveStorageLayerId(resource)
                ?? -1;
            FeatureServerLog.LayerMetadataFailed(logger, serviceId, resolvedLayerId, ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Layer metadata retrieval failed");
        }
    }

    private sealed class ServiceMetadataBuildContext
    {
        internal required MetadataV2Service Service { get; init; }
        internal required IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> Publications { get; init; }
        internal required MetadataV2GraphSnapshot Snapshot { get; init; }
        internal required QueryLimits Limits { get; init; }
    }

    private sealed class LayerMetadataBuildArgs
    {
        internal required LayerMetadataCacheKeyInput CacheInput { get; init; }
        internal required MetadataV2Object Resource { get; init; }
        internal required MetadataV2Object MetadataResource { get; init; }
        internal required FeatureServerExtrusionInfo? ExtrusionInfo { get; init; }
        internal required IServiceProvider Services { get; init; }
        internal required CancellationToken CancellationToken { get; init; }
    }

    private sealed class RelationshipAccessContext
    {
        internal required MetadataV2Service Service { get; init; }
        internal required MetadataV2Object SchemaResource { get; init; }
        internal required MetadataV2GraphSnapshot Snapshot { get; init; }
    }

    private static async Task<ServiceMetadataCacheKeyInput> BuildServiceMetadataCacheInputAsync(
        HttpContext context,
        ServiceMetadataBuildContext input,
        CancellationToken cancellationToken)
    {
        var featureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var branchVersioningEnabled = await HasBranchVersionedPublicationsAsync(
            context, input.Service, input.Publications, input.Snapshot, cancellationToken).ConfigureAwait(false);
        var maskedPublications = await HideMaskedFieldsAsync(context, input.Publications, cancellationToken).ConfigureAwait(false);
        var srid = input.Service.SpatialReference?.ResolveSrid() ?? SpatialReference.WGS84.Wkid;
        var spatialReferenceUnits = await ResolveServiceSpatialReferenceUnitsAsync(
            context, srid, cancellationToken).ConfigureAwait(false);
        return new ServiceMetadataCacheKeyInput
        {
            Snapshot = input.Snapshot,
            Service = input.Service,
            Publications = maskedPublications,
            WritableSources = await ResolveWritableSourcesAsync(context,
                maskedPublications.Select(pair => new PublicationEditTarget(input.Snapshot, input.Service, pair.Publication)),
                cancellationToken).ConfigureAwait(false),
            Limits = input.Limits,
            SupportsGeobufOutput = featureReader is IGeobufFeatureStore,
            SupportsAttachmentUploads = HasAttachmentSurface(context.RequestServices),
            BranchVersioningEnabled = branchVersioningEnabled,
            VersionManagementEnabled = IsVersionManagementAvailable(context, branchVersioningEnabled),
            OfflineSyncEnabled = CapabilityFlagOptions.IsExperimentalEnabled(
                context.RequestServices.GetRequiredService<IConfiguration>(),
                "sync.offline"),
            VersionManagementServerUrl = GeoServicesServiceUrls.RequestedLocation(
                context, input.Service.EffectivePublicName, "VersionManagementServer"),
            SpatialReferenceUnits = spatialReferenceUnits
        };
    }

    private sealed record LayerTopFeaturesProbe
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required MetadataV2Service Service { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required MetadataV2Layer Publication { get; init; }
        public required IFeatureReader FallbackReader { get; init; }
    }

    private static bool IsReturnDomainNamesRequested(HttpContext context)
        => TryParseBoolValue(ToCaseInsensitiveDictionary(context.Request.Query), "returnDomainNames", false, out var value, out _)
           && value;

    private static async Task<string> ResolveServiceSpatialReferenceUnitsAsync(
        HttpContext context,
        int srid,
        CancellationToken cancellationToken)
    {
        var classifier = context.RequestServices.GetService<IGeographicSridClassifier>();
        if (classifier is null)
        {
            return ResolveGeoServicesSpatialReferenceUnits(srid);
        }

        var isGeographic = await classifier.IsGeographicAsync(srid, cancellationToken).ConfigureAwait(false);
        if (isGeographic)
        {
            return "esriDecimalDegrees";
        }

        var linearUnitFactor = await classifier.TryResolveLinearUnitFactorAsync(srid, cancellationToken).ConfigureAwait(false);
        return ResolveGeoServicesSpatialReferenceUnits(srid, new GeoServicesSrsUnitHint
        {
            Kind = GeoServicesSrsKind.Projected,
            LinearUnitFactor = linearUnitFactor
        });
    }

    private static async Task<bool> ResolveLayerSupportsTopFeaturesAsync(
        HttpContext context,
        LayerTopFeaturesProbe probe,
        CancellationToken cancellationToken)
    {
        if (!ServiceSupportsAdvancedQueriesV2(probe.Service)
            || ResolveFeatureServerStorageLayerIdV2(probe.Snapshot, probe.Publication, probe.Resource) is not { } storageLayerId)
        {
            return false;
        }

        try
        {
            var router = context.RequestServices.GetService<FeatureProviderQueryRouter>();
            if (router is null || !TileFeatureProviderResolver.RequiresRouting(probe.Snapshot, probe.Publication))
            {
                return probe.FallbackReader is not IFeatureDataProvider fallbackProvider
                    || fallbackProvider.Capabilities.SupportsTopFeatures;
            }

            var binding = await router.ResolveBindingAsync(
                probe.Snapshot, probe.Service, probe.Resource, probe.Publication,
                storageLayerId, FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
            return binding.Provider.Capabilities.SupportsTopFeatures
                && (binding.Provider is not IBindableFeatureDataProvider bindable
                    || bindable.CreateReaderForBinding(binding).SupportsTopFeatures);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static JsonMetadataCacheRequest<FeatureServerResponse> CreateServiceMetadataCacheRequest(
        ServiceMetadataCacheKeyInput input,
        HttpContext context,
        CancellationToken cancellationToken) =>
        new()
        {
            CacheKey = FeatureServerMetadataCacheHelper.BuildServiceMetadataKey(input),
            TypeInfo = FeatureServerJsonContext.Default.FeatureServerResponse,
            BuildAsync = async () =>
            {
                var extent = await ResolveServiceExtentAsync(input, context, cancellationToken).ConfigureAwait(false);
                return MapServiceToResponseV2(
                    input.Service,
                    input.Publications,
                    new(input.Snapshot, input.WritableSources),
                    input.Limits,
                    supportsGeobufOutput: input.SupportsGeobufOutput,
                    supportsAttachmentUploads: input.SupportsAttachmentUploads,
                    branchVersioningEnabled: input.BranchVersioningEnabled,
                    versionManagementEnabled: input.VersionManagementEnabled,
                    offlineSyncEnabled: input.OfflineSyncEnabled,
                    versionManagementServerUrl: input.VersionManagementServerUrl) with
                {
                    Units = input.SpatialReferenceUnits ?? ResolveGeoServicesSpatialReferenceUnits(
                        input.Service.SpatialReference?.ResolveSrid() ?? SpatialReference.WGS84.Wkid),
                    InitialExtent = extent,
                    FullExtent = extent
                };
            }
        };

    private static JsonMetadataCacheRequest<LayerResponse> CreateLayerMetadataCacheRequest(LayerMetadataBuildArgs args) =>
        new()
        {
            CacheKey = FeatureServerMetadataCacheHelper.BuildLayerMetadataKey(args.CacheInput),
            TypeInfo = FeatureServerJsonContext.Default.LayerResponse,
            BuildAsync = () => BuildLayerMetadataResponseAsync(args)
        };

    private sealed class LayerMetadataInputContext
    {
        internal required MetadataV2GraphSnapshot Snapshot { get; init; }
        internal required MetadataV2Service Service { get; init; }
        internal required MetadataV2Layer Publication { get; init; }
        internal required MetadataV2Object Resource { get; init; }
        internal required MetadataV2Object SchemaResource { get; init; }
        internal required MetadataV2Object MetadataResource { get; init; }
        internal required QueryLimits Limits { get; init; }
        internal required IFeatureReader FeatureReader { get; init; }
    }

    private static async Task<LayerMetadataCacheKeyInput> BuildLayerMetadataCacheInputAsync(
        HttpContext context,
        LayerMetadataInputContext input,
        CancellationToken cancellationToken)
        => new()
        {
            Snapshot = input.Snapshot,
            Service = input.Service,
            Publication = input.Publication,
            SchemaResource = input.SchemaResource,
            WritableSources = await ResolveWritableSourcesAsync(context,
                [new PublicationEditTarget(input.Snapshot, input.Service, input.Publication)], cancellationToken).ConfigureAwait(false),
            Limits = input.Limits,
            SupportsGeobufOutput = input.FeatureReader is IGeobufFeatureStore,
            SupportsAttachmentUploads = HasAttachmentSurface(context.RequestServices),
            BranchVersioningEnabled = await IsPublicationBranchVersioningAvailableAsync(
                context, input.Service, input.Resource, input.Publication, input.Snapshot, cancellationToken).ConfigureAwait(false),
            OfflineSyncEnabled = CapabilityFlagOptions.IsExperimentalEnabled(
                context.RequestServices.GetRequiredService<IConfiguration>(),
                "sync.offline"),
            SupportsTopFeaturesQuery = await ResolveLayerSupportsTopFeaturesAsync(
                context,
                new LayerTopFeaturesProbe
                {
                    Snapshot = input.Snapshot,
                    Service = input.Service,
                    Resource = input.Resource,
                    Publication = input.Publication,
                    FallbackReader = input.FeatureReader
                },
                cancellationToken).ConfigureAwait(false),
            ReturnDomainNames = IsReturnDomainNamesRequested(context),
            VisibleRelationships = input.MetadataResource.Relationships
        };

    private static async Task<LayerResponse> BuildLayerMetadataResponseAsync(LayerMetadataBuildArgs args)
    {
        var input = args.CacheInput;
        var timeInfo = GeoServicesWithheldFields.WithoutWithheldTimeFields(
            input.SchemaResource,
            await BuildTimeInfoV2Async(
                new MetadataV2ServiceLayerTriple(input.Service, input.Publication, args.Resource) { Snapshot = input.Snapshot },
                args.Services,
                args.CancellationToken).ConfigureAwait(false));
        var drawingInfo = GeoServicesLayerDrawingInfo.ResolveVisible(args.Resource, input.SchemaResource, input.Snapshot);
        var popupInfo = GeoServicesWithheldFields.WithoutWithheldReferences(
            ResolvePopupInfoV2(args.Resource), input.SchemaResource);

        // Edit constraints (composite ownership) come from every relationship, including ones the
        // caller cannot see; only the advertised relationship list is filtered.
        var response = MapLayerToResponseV2(
            input.Service,
            input.SchemaResource,
            input.Publication,
            new(input.Snapshot, input.WritableSources),
            input.Limits,
            timeInfo,
            drawingInfo: drawingInfo,
            popupInfo: popupInfo,
            extrusionInfo: WithoutWithheldExtrusion(input.SchemaResource, args.ExtrusionInfo),
            supportsGeobufOutput: input.SupportsGeobufOutput,
            supportsAttachmentUploads: input.SupportsAttachmentUploads,
            branchVersioningEnabled: input.BranchVersioningEnabled,
            offlineSyncEnabled: input.OfflineSyncEnabled,
            authorizedRelationships: BuildRelationshipResponseV2(args.MetadataResource, input.Snapshot, input.Service));
        return ApplyLayerMetadataProjections(response, new LayerMetadataProjectionOptions
        {
            ReturnDomainNames = input.ReturnDomainNames,
            SupportsTopFeaturesQuery = input.SupportsTopFeaturesQuery
        });
    }

    private static async Task<MetadataV2Object> ResolveAuthorizedRelationshipsResourceAsync(
        HttpContext context,
        RelationshipAccessContext input,
        CancellationToken cancellationToken)
    {
        if (input.SchemaResource.Relationships.Count == 0)
        {
            return input.SchemaResource;
        }

        var allPairs = GetRoutableFeaturePublicationsV2(input.Service, input.Snapshot, context);
        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context, allPairs.Select(pair => pair.Resource), input.Service,
            AuthorizationOperation.Metadata, cancellationToken).ConfigureAwait(false);
        var accessibleResources = FilterAccessibleLayersV2(access, input.Snapshot, allPairs)
            .Select(pair => pair.Resource.Metadata.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return input.SchemaResource with
        {
            Relationships = [.. input.SchemaResource.Relationships
                .Where(relationship => accessibleResources.Contains(relationship.RelatedResourceId))]
        };
    }

    // Field names the caller's masks withhold are left out of schema listings, as hidden fields are.
    private static Task<MetadataV2Object> HideMaskedFieldsAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
        => GeoServicesWithheldFields.HideMaskedFieldsAsync(context, resource, cancellationToken);

    // A layer refused to the caller is left out of the listing; requesting it directly still answers 403.
    private static async Task<IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)>> HideMaskedFieldsAsync(
        HttpContext context,
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        CancellationToken cancellationToken)
    {
        var visible = new List<(MetadataV2Layer Publication, MetadataV2Object Resource)>(publications.Count);
        foreach (var (publication, resource) in publications)
        {
            if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, resource, cancellationToken).ConfigureAwait(false)
                is { } callerResource)
            {
                visible.Add((publication, callerResource));
            }
        }

        return visible;
    }

    // Extrusion over a withheld field would name it and draw its values as heights.
    private static FeatureServerExtrusionInfo? WithoutWithheldExtrusion(
        MetadataV2Object schemaResource, FeatureServerExtrusionInfo? extrusionInfo)
        => schemaResource.IsHiddenSchemaField(extrusionInfo?.HeightField)
           || schemaResource.IsHiddenSchemaField(extrusionInfo?.BaseHeightField)
            ? null
            : extrusionInfo;

    private static IReadOnlyList<string> ValidateExtrusionInfoV2(
        MetadataV2Object resource,
        out FeatureServerExtrusionInfo? extrusionInfo)
    {
        extrusionInfo = null;

        if (resource.Extrusion is null)
        {
            return Array.Empty<string>();
        }

        var errors = MetadataV2ExtrusionValidator.Validate(resource.Extrusion, resource.SchemaFields);
        if (errors.Count > 0)
        {
            return errors;
        }

        MetadataV2VerticalUnits.TryNormalize(resource.Extrusion.Unit, out var normalizedUnit);
        extrusionInfo = new FeatureServerExtrusionInfo
        {
            Enabled = true,
            HeightField = resource.Extrusion.HeightField,
            BaseHeightField = resource.Extrusion.BaseHeightField,
            Unit = normalizedUnit,
            DefaultHeight = resource.Extrusion.DefaultHeight,
            MaterialHint = resource.Extrusion.MaterialHint
        };
        return Array.Empty<string>();
    }

    private static JsonElement? ResolvePopupInfoV2(MetadataV2Object resource)
    {
        if (resource.Extensions is not null
            && (resource.Extensions.TryGetValue("geoservices:popupInfo", out var popupInfo)
                || resource.Extensions.TryGetValue("popupInfo", out popupInfo))
            && popupInfo.ValueKind != JsonValueKind.Null
            && popupInfo.ValueKind != JsonValueKind.Undefined)
        {
            return popupInfo;
        }

        return null;
    }

    // In production, authentication is required when neither the service nor any layer declares an access policy, so an unconfigured service does not leak metadata; non-production still allows anonymous metadata reads.
    private static bool RequiresDefaultMetadataAuthenticationV2(
        HttpContext context,
        bool hasServicePolicy,
        bool hasLayerPolicy)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            return false;
        }

        var environment = context.RequestServices.GetRequiredService<IHostEnvironment>();
        if (!environment.IsProduction())
        {
            return false;
        }

        return !hasServicePolicy && !hasLayerPolicy;
    }
}
